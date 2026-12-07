using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Abstractions;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Kavita.API.Database;
using Kavita.API.Services;
using Kavita.API.Services.Helpers;
using Kavita.API.Services.SignalR;
using Kavita.Common.Extensions;
using Kavita.Common.Helpers;
using Kavita.Models.DTOs.SignalR;
using Kavita.Models.Entities;
using Kavita.Models.Entities.Enums;
using Kavita.Models.Entities.Interfaces;
using Kavita.Models.Images;
using Kavita.Services.Comparators;
using Kavita.Services.Extensions;
using Kavita.Services.Scanner;
using Microsoft.Extensions.Logging;

namespace Kavita.Services;

/// <summary>
/// Cover generation for GDS libraries. Follows <see cref="MetadataService"/>, with kavita.yaml deciding each file's cover:
/// <list type="bullet">
/// <item><c>FIRST</c>: the file makes no cover of its own, it shares the series' first cover</item>
/// <item><c>TEXT</c>: the file's own cover, made again whenever the chapter has none</item>
/// <item>anything else: a base64 encoded image</item>
/// </list>
/// A cover.(jpg|png|webp) beside the files is the series cover
/// </summary>
public class MetadataServiceGds(
    IUnitOfWork unitOfWork,
    ILogger<MetadataServiceGds> logger,
    IEventHub eventHub,
    ICacheHelper cacheHelper,
    IReadingItemService readingItemService,
    IDirectoryService directoryService,
    IImageFileService imageFileService,
    IMediaErrorService mediaErrorService) : IMetadataServiceGds
{
    public const string Name = "MetadataServiceGDS";
    private const string GdsCoverFirst = "FIRST";
    private const string GdsCoverText = "TEXT";
    private static readonly string[] SeriesCoverExtensions = ["jpg", "png", "webp"];

    private readonly List<SignalRMessageDto> _updateEvents = [];

    private async Task<bool> UpdateChapterCoverImageAsync(Chapter? chapter, bool forceUpdate, bool forceColorScape, GdsInfo? gdsInfo,
        CancellationToken ct)
    {
        if (chapter == null) return false;

        var firstFile = chapter.Files.MinBy(x => x.Chapter);
        if (firstFile == null) return false;

        await UnlockIfFileMissingAsync(chapter, ct);

        var gdsCover = GetGdsCover(gdsInfo, firstFile.FilePath);
        var missingTextCover = !chapter.CoverImageLocked && gdsCover == GdsCoverText && chapter.CoverImageFile == null;

        var sourceFile = directoryService.FileSystem.FileInfo.New(firstFile.FilePath);
        if (!missingTextCover && !cacheHelper.ShouldUpdateCoverImage(CoverPath(chapter), HasCoverSourceChanged(chapter, sourceFile),
                forceUpdate, chapter.CoverImageLocked))
        {
            if (NeedsColorSpace(chapter, forceColorScape))
            {
                await imageFileService.RefreshColorsAsync(chapter, commit: false, ct);
                _updateEvents.Add(MessageFactory.CoverUpdateEvent(chapter.Id, MessageFactoryEntityTypes.Chapter));
            }

            return false;
        }

        // The series' first cover is shared to this chapter once the series is done
        if (gdsCover == GdsCoverFirst) return true;

        logger.LogDebug("[MetadataServiceGDS] Generating cover image for {File}", firstFile.FilePath);

        if (!await TryWriteGdsChapterCoverAsync(chapter, firstFile, gdsCover, ct))
        {
            if (!string.IsNullOrEmpty(gdsCover))
            {
                logger.LogWarning("[MetadataServiceGDS] Fallback cover generation for {File}", firstFile.FilePath);
            }

            await WriteChapterCoverAsync(chapter, firstFile, ct);
        }

        if (sourceFile.Exists)
        {
            chapter.CoverFileWriteTimeUtc = sourceFile.LastWriteTimeUtc;
        }

        unitOfWork.ChapterRepository.Update(chapter);
        _updateEvents.Add(MessageFactory.CoverUpdateEvent(chapter.Id, MessageFactoryEntityTypes.Chapter));

        return true;
    }

    /// <returns>False when kavita.yaml has no usable cover for the file, so it is read from the file</returns>
    private async Task<bool> TryWriteGdsChapterCoverAsync(Chapter chapter, MangaFile file, string? gdsCover, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(gdsCover)) return false;

        if (gdsCover == GdsCoverText)
        {
            await WriteChapterCoverAsync(chapter, file, ct);
            return true;
        }

        var bytes = DecodeBase64(gdsCover);
        if (bytes == null) return false;

        try
        {
            await imageFileService.SetCoverAsync(chapter, new ImageSource.FromBytes(bytes),
                new CoverWrite(ImageOrigin.Scan, Lock: chapter.CoverImageLocked), commit: false, ct);
            logger.LogDebug("[MetadataServiceGDS] Saved GDS cover for {Key}", directoryService.FileSystem.Path.GetFileName(file.FilePath));

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "[MetadataServiceGDS] The kavita.yaml cover for {File} could not be read", file.FilePath);
            return false;
        }
    }

    private static byte[]? DecodeBase64(string value)
    {
        try
        {
            return Convert.FromBase64String(value);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <remarks>A cover that cannot be read clears the chapter, so the UI shows its placeholder as it always has</remarks>
    private async Task WriteChapterCoverAsync(Chapter chapter, MangaFile file, CancellationToken ct)
    {
        using var cover = readingItemService.OpenCover(file.FilePath, file.Format);
        if (cover == null)
        {
            await imageFileService.ClearCoverAsync(chapter, commit: false, ct);
            return;
        }

        try
        {
            await imageFileService.SetCoverAsync(chapter, cover.Source,
                new CoverWrite(ImageOrigin.Scan, Lock: chapter.CoverImageLocked), commit: false, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "[MetadataServiceGDS] The cover image in {File} could not be read. Defaulting to no cover image", file.FilePath);
            var producer = file.Format switch
            {
                MangaFormat.Archive => MediaErrorProducer.ArchiveService,
                MangaFormat.Epub or MangaFormat.Pdf or MangaFormat.Text => MediaErrorProducer.BookService,
                _ => MediaErrorProducer.Scanner,
            };
            await mediaErrorService.ReportMediaIssueAsync(file.FilePath, producer, MediaErrorReason.CoverFailed, ex, ct);
            await imageFileService.ClearCoverAsync(chapter, commit: false, ct);
        }
    }

    private string CoverPath(IHasCoverImageFile entity) =>
        directoryService.FileSystem.Path.Join(directoryService.CoverImageDirectory, entity.CoverImageFile?.FileName);

    /// <summary>
    /// Points the volume or series at its cover source's row, or clears it when the source has no cover
    /// </summary>
    private async Task ShareOrClearAsync(IHasCoverImageFile target, IHasCoverImageFile source, CancellationToken ct)
    {
        if (source.CoverImageFile == null)
        {
            await imageFileService.ClearCoverAsync(target, commit: false, ct);
            return;
        }

        await imageFileService.ShareCoverAsync(target, source, lockBoth: false, commit: false, ct);
    }

    private async Task UnlockIfFileMissingAsync(IHasLockableCoverImageFile entity, CancellationToken ct)
    {
        if (!entity.CoverImageLocked || imageFileService.HasCoverFile(entity)) return;

        await imageFileService.UpdateLockAsync(entity, false, commit: false, ct);
    }

    /// <remarks>A null stamp (no cover made since v0.9.2) counts as changed, so each cover is made once more</remarks>
    private static bool HasCoverSourceChanged(Chapter chapter, IFileInfo source)
    {
        if (!source.Exists) return false;
        return chapter.CoverFileWriteTimeUtc == null ||
               !FolderChangeCheck.IsSameWriteTime(chapter.CoverFileWriteTimeUtc.Value, source.LastWriteTimeUtc);
    }

    private static bool NeedsColorSpace(IHasCoverImageFile entity, bool force)
    {
        var row = entity.CoverImageFile;
        if (row == null) return false;
        if (force) return true;

        return string.IsNullOrEmpty(row.PrimaryColor) || string.IsNullOrEmpty(row.SecondaryColor);
    }

    private async Task<bool> UpdateVolumeCoverImageAsync(Volume? volume, bool forceUpdate, bool forceColorScape, CancellationToken ct)
    {
        if (volume == null) return false;

        volume.Chapters ??= new List<Chapter>();
        await UnlockIfFileMissingAsync(volume, ct);

        var coverChapter = volume.CoverImageLocked ? null : GetVolumeCoverChapter(volume);
        var coverMoved = coverChapter != null && !ReferenceEquals(coverChapter.CoverImageFile, volume.CoverImageFile);

        if (!cacheHelper.ShouldUpdateCoverImage(CoverPath(volume), false, forceUpdate || coverMoved))
        {
            if (NeedsColorSpace(volume, forceColorScape))
            {
                await imageFileService.RefreshColorsAsync(volume, commit: false, ct);
                _updateEvents.Add(MessageFactory.CoverUpdateEvent(volume.Id, MessageFactoryEntityTypes.Volume));
            }

            return false;
        }

        if (volume.CoverImageLocked)
        {
            await imageFileService.RefreshColorsAsync(volume, commit: false, ct);
        }
        else
        {
            if (coverChapter == null) return false;
            await ShareOrClearAsync(volume, coverChapter, ct);
        }

        _updateEvents.Add(MessageFactory.CoverUpdateEvent(volume.Id, MessageFactoryEntityTypes.Volume));

        return true;
    }

    private static Chapter? GetVolumeCoverChapter(Volume volume) =>
        volume.Chapters.FirstOrDefault(x => x.MinNumber.Is(1f))
        ?? volume.Chapters.MinBy(x => x.SortOrder, ChapterSortComparerDefaultFirst.Default);

    private async Task UpdateSeriesCoverImageAsync(Series? series, bool forceUpdate, bool forceColorScape, CancellationToken ct)
    {
        if (series == null) return;

        series.Volumes ??= [];
        await UnlockIfFileMissingAsync(series, ct);

        var folderCover = FindSeriesFolderCover(series);
        if (folderCover != null)
        {
            await UpdateSeriesCoverFromFolderAsync(series, folderCover, forceUpdate, forceColorScape, ct);
            return;
        }

        var coverSource = series.GetCoverSource();
        var coverMoved = !series.CoverImageLocked && !ReferenceEquals(coverSource?.CoverImageFile, series.CoverImageFile);

        if (!cacheHelper.ShouldUpdateCoverImage(CoverPath(series), false, forceUpdate || coverMoved, series.CoverImageLocked))
        {
            if (NeedsColorSpace(series, forceColorScape))
            {
                await imageFileService.RefreshColorsAsync(series, commit: false, ct);
                _updateEvents.Add(MessageFactory.CoverUpdateEvent(series.Id, MessageFactoryEntityTypes.Series));
            }

            return;
        }

        if (coverSource == null)
        {
            await imageFileService.ClearCoverAsync(series, commit: false, ct);
        }
        else
        {
            await ShareOrClearAsync(series, coverSource, ct);
        }

        _updateEvents.Add(MessageFactory.CoverUpdateEvent(series.Id, MessageFactoryEntityTypes.Series));
    }

    /// <summary>
    /// cover.(jpg|png|webp) in the folder of the series' first file
    /// </summary>
    private IFileInfo? FindSeriesFolderCover(Series series)
    {
        var firstFile = SeriesService.GetFirstChapterForMetadata(series)?.Files.FirstOrDefault();
        var folder = firstFile == null ? null : directoryService.FileSystem.Path.GetDirectoryName(firstFile.FilePath);
        if (string.IsNullOrEmpty(folder)) return null;

        return SeriesCoverExtensions
            .Select(ext => directoryService.FileSystem.FileInfo.New(directoryService.FileSystem.Path.Join(folder, $"cover.{ext}")))
            .FirstOrDefault(file => file.Exists);
    }

    private async Task UpdateSeriesCoverFromFolderAsync(Series series, IFileInfo folderCover, bool forceUpdate, bool forceColorScape,
        CancellationToken ct)
    {
        // The series keeps its own row for this cover, so a cover shared from a chapter is replaced
        var inputHash = $"{folderCover.FullName}|{folderCover.Length}|{folderCover.LastWriteTimeUtc.Ticks}";
        var isCurrent = series.CoverImageFile is { Kind: ImageKind.SeriesCover } row && row.InputHash == inputHash;

        if (!cacheHelper.ShouldUpdateCoverImage(CoverPath(series), !isCurrent, forceUpdate, series.CoverImageLocked))
        {
            if (NeedsColorSpace(series, forceColorScape))
            {
                await imageFileService.RefreshColorsAsync(series, commit: false, ct);
                _updateEvents.Add(MessageFactory.CoverUpdateEvent(series.Id, MessageFactoryEntityTypes.Series));
            }

            return;
        }

        try
        {
            await imageFileService.SetCoverAsync(series, new ImageSource.FromFile(folderCover.FullName),
                new CoverWrite(ImageOrigin.Scan, Lock: series.CoverImageLocked, InputHash: inputHash), commit: false, ct);
            _updateEvents.Add(MessageFactory.CoverUpdateEvent(series.Id, MessageFactoryEntityTypes.Series));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "[MetadataServiceGDS] The series cover {File} could not be read", folderCover.FullName);
        }
    }

    /// <summary>
    /// Text series, kavita.yaml's <c>first_cover</c> action or a .firstcover marker beside, above or two above the series folder
    /// </summary>
    private bool ShouldUseFirstCover(Series series, GdsInfo? gdsInfo)
    {
        if (series.Format == MangaFormat.Text) return true;

        if (gdsInfo?.Action != null && gdsInfo.Action.TryGetValue("first_cover", out var firstCover) && firstCover == "true")
        {
            return true;
        }

        if (string.IsNullOrEmpty(series.FolderPath)) return false;

        var path = directoryService.FileSystem.Path;
        var parent = path.GetDirectoryName(series.FolderPath);
        var grandParent = string.IsNullOrEmpty(parent) ? null : path.GetDirectoryName(parent);

        return new[] { grandParent, parent, series.FolderPath }
            .Where(folder => !string.IsNullOrEmpty(folder))
            .Any(folder => path.Exists(path.Join(folder, ".firstcover")));
    }

    /// <summary>
    /// Every unlocked volume and chapter shares the series cover, else the first chapter cover found
    /// </summary>
    private async Task ShareFirstCoverAsync(Series series, CancellationToken ct)
    {
        IHasCoverImageFile? source = series.CoverImageFile != null
            ? series
            : series.Volumes.SelectMany(v => v.Chapters).FirstOrDefault(c => c.CoverImageFile != null);
        if (source?.CoverImageFile == null) return;

        foreach (var volume in series.Volumes)
        {
            await ShareIfUnlockedAsync(volume, source, ct);
            foreach (var chapter in volume.Chapters)
            {
                await ShareIfUnlockedAsync(chapter, source, ct);
            }
        }

        await ShareIfUnlockedAsync(series, source, ct);
    }

    private async Task ShareIfUnlockedAsync(IHasLockableCoverImageFile target, IHasCoverImageFile source, CancellationToken ct)
    {
        if (target.CoverImageLocked || ReferenceEquals(target, source) ||
            ReferenceEquals(target.CoverImageFile, source.CoverImageFile))
        {
            return;
        }

        await imageFileService.ShareCoverAsync(target, source, lockBoth: false, commit: false, ct);
    }

    private async Task ProcessSeriesCoverGen(Series series, bool forceUpdate, bool forceColorScape, GdsInfo? gdsInfo, CancellationToken ct)
    {
        logger.LogDebug("[MetadataServiceGDS] Processing cover image generation for series: {SeriesName}", series.OriginalName);
        try
        {
            var totalVolumes = series.Volumes.Count;
            var volumeIndex = 0;
            var anyVolumeUpdated = false;
            foreach (var volume in series.Volumes)
            {
                var anyChapterUpdated = false;
                foreach (var chapter in volume.Chapters)
                {
                    anyChapterUpdated |= await UpdateChapterCoverImageAsync(chapter, forceUpdate, forceColorScape, gdsInfo, ct);
                }

                anyVolumeUpdated |= await UpdateVolumeCoverImageAsync(volume, anyChapterUpdated || forceUpdate, forceColorScape, ct);

                await eventHub.SendMessageAsync(MessageFactory.NotificationProgress,
                    MessageFactory.CoverUpdateProgressEvent(series.LibraryId, volumeIndex / (float) totalVolumes, ProgressEventType.Started, series.Name), ct: ct);

                volumeIndex++;
            }

            await UpdateSeriesCoverImageAsync(series, anyVolumeUpdated || forceUpdate, forceColorScape, ct);

            if (ShouldUseFirstCover(series, gdsInfo))
            {
                await ShareFirstCoverAsync(series, ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[MetadataServiceGDS] There was an exception during cover generation for {SeriesName} ", series.Name);
        }
    }

    private string? GetGdsCover(GdsInfo? gdsInfo, string filePath)
    {
        if (gdsInfo == null) return null;

        var fileName = directoryService.FileSystem.Path.GetFileName(filePath);
        return GdsUtil.GetGdsFile(gdsInfo, fileName)?.Cover;
    }

    [DisableConcurrentExecution(timeoutInSeconds: 60 * 60 * 60)]
    [AutomaticRetry(Attempts = 3, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public async Task GenerateCoversForLibrary(int libraryId, bool forceUpdate = false, bool forceColorScape = false,
        CancellationToken ct = default)
    {
        var library = await unitOfWork.LibraryRepository.GetLibraryForIdAsync(libraryId, ct: ct);
        if (library == null || library.Type != LibraryType.GDS) return;

        logger.LogInformation("[MetadataServiceGDS] Beginning cover generation refresh of {LibraryName}", library.Name);
        _updateEvents.Clear();

        var chunkInfo = await unitOfWork.SeriesRepository.GetChunkInfoAsync(library.Id, ct);
        var stopwatch = Stopwatch.StartNew();
        long totalTime = 0;
        logger.LogInformation("[MetadataServiceGDS] Refreshing Library {LibraryName} for cover generation. Total Items: {TotalSize}. Total Chunks: {TotalChunks} with {ChunkSize} size",
            library.Name, chunkInfo.TotalSize, chunkInfo.TotalChunks, chunkInfo.ChunkSize);
        await eventHub.SendMessageAsync(MessageFactory.NotificationProgress,
            MessageFactory.CoverUpdateProgressEvent(library.Id, 0F, ProgressEventType.Started, $"Starting {library.Name}"), ct: ct);

        for (var chunk = 1; chunk <= chunkInfo.TotalChunks; chunk++)
        {
            if (chunkInfo.TotalChunks == 0) continue;
            totalTime += stopwatch.ElapsedMilliseconds;
            stopwatch.Restart();

            logger.LogDebug("[MetadataServiceGDS] Processing chunk {ChunkNumber} / {TotalChunks} with size {ChunkSize}. Series ({SeriesStart} - {SeriesEnd})",
                chunk, chunkInfo.TotalChunks, chunkInfo.ChunkSize, chunk * chunkInfo.ChunkSize, (chunk + 1) * chunkInfo.ChunkSize);

            var nonLibrarySeries = await unitOfWork.SeriesRepository.GetFullSeriesForLibraryIdAsync(library.Id,
                new UserParams { PageNumber = chunk, PageSize = chunkInfo.ChunkSize }, ct);
            logger.LogDebug("[MetadataServiceGDS] Fetched {SeriesCount} series for refresh", nonLibrarySeries.Count);

            var seriesIndex = 0;
            foreach (var series in nonLibrarySeries)
            {
                var index = (chunk - 1) * chunkInfo.ChunkSize + seriesIndex;
                var progress = Math.Max(0F, Math.Min(1F, index * 1F / chunkInfo.TotalSize));
                await eventHub.SendMessageAsync(MessageFactory.NotificationProgress,
                    MessageFactory.CoverUpdateProgressEvent(library.Id, progress, ProgressEventType.Updated, series.Name), ct: ct);

                try
                {
                    var gdsInfo = GdsUtil.GetGdsInfoBySeries(series);
                    await ProcessSeriesCoverGen(series, forceUpdate, forceColorScape, gdsInfo, ct);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "[MetadataServiceGDS] There was an exception during cover generation refresh for {SeriesName}", series.Name);
                }

                seriesIndex++;
            }

            await unitOfWork.CommitAsync(ct);
            imageFileService.DeleteReplacedFiles();
            await FlushEvents(ct);

            logger.LogInformation("[MetadataServiceGDS] Processed {SeriesStart} - {SeriesEnd} out of {TotalSeries} series in {ElapsedScanTime} milliseconds for {LibraryName}",
                chunk * chunkInfo.ChunkSize, chunk * chunkInfo.ChunkSize + nonLibrarySeries.Count, chunkInfo.TotalSize, stopwatch.ElapsedMilliseconds, library.Name);
        }

        await eventHub.SendMessageAsync(MessageFactory.NotificationProgress,
            MessageFactory.CoverUpdateProgressEvent(library.Id, 1F, ProgressEventType.Ended, "Complete"), ct: ct);
        logger.LogInformation("[MetadataServiceGDS] Updated covers for {SeriesNumber} series in library {LibraryName} in {ElapsedMilliseconds} milliseconds total",
            chunkInfo.TotalSize, library.Name, totalTime);
    }

    public async Task RemoveAbandonedMetadataKeys(CancellationToken ct = default)
    {
        await unitOfWork.TagRepository.RemoveAllTagNoLongerAssociated(ct);
        await unitOfWork.PersonRepository.RemoveAllPeopleNoLongerAssociated(ct);
        await unitOfWork.GenreRepository.RemoveAllGenreNoLongerAssociated(ct: ct);
        await unitOfWork.CollectionTagRepository.RemoveCollectionsWithoutSeries(ct);
        await unitOfWork.AppUserProgressRepository.CleanupAbandonedChapters(ct);
    }

    public async Task GenerateCoversForSeries(int libraryId, int seriesId, bool forceUpdate = true, bool forceColorScape = false,
        GdsInfo? gdsInfo = null, CancellationToken ct = default)
    {
        var series = await unitOfWork.SeriesRepository.GetFullSeriesForSeriesIdAsync(seriesId, ct);
        if (series == null)
        {
            logger.LogError("[MetadataServiceGDS] Series {SeriesId} was not found on Library {LibraryId}", seriesId, libraryId);
            return;
        }

        await GenerateCoversForSeries(series, forceUpdate, forceColorScape, gdsInfo ?? GdsUtil.GetGdsInfoBySeries(series), ct);
    }

    public async Task GenerateCoversForSeries(Series series, bool forceUpdate = false, bool forceColorScape = true, GdsInfo? gdsInfo = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        await eventHub.SendMessageAsync(MessageFactory.NotificationProgress,
            MessageFactory.CoverUpdateProgressEvent(series.LibraryId, 0F, ProgressEventType.Started, series.Name), ct: ct);

        await ProcessSeriesCoverGen(series, forceUpdate, forceColorScape, gdsInfo, ct);
        if (unitOfWork.HasChanges())
        {
            await unitOfWork.CommitAsync(ct);
            logger.LogInformation("[MetadataServiceGDS] Updated covers for {SeriesName} in {ElapsedMilliseconds} milliseconds",
                series.Name, sw.ElapsedMilliseconds);
        }

        imageFileService.DeleteReplacedFiles();

        await eventHub.SendMessageAsync(MessageFactory.NotificationProgress,
            MessageFactory.CoverUpdateProgressEvent(series.LibraryId, 1F, ProgressEventType.Ended, series.Name), ct: ct);
        await eventHub.SendMessageAsync(MessageFactory.CoverUpdate,
            MessageFactory.CoverUpdateEvent(series.Id, MessageFactoryEntityTypes.Series), false, ct);
        await FlushEvents(ct);
    }

    private async Task FlushEvents(CancellationToken ct = default)
    {
        logger.LogDebug("Dispatching {Count} update events", _updateEvents.Count);
        foreach (var updateEvent in _updateEvents)
        {
            await eventHub.SendMessageAsync(MessageFactory.CoverUpdate, updateEvent, false, ct);
        }

        _updateEvents.Clear();
    }
}
