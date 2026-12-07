using System;
using System.Security;
using Kavita.Models.Entities.Enums;
using NetVips;

namespace Kavita.Services.Images;

/// <summary>
/// GDS: draws a cover for a text file, its title in white on a solid background.
/// The image pipeline sizes and encodes the result like any other cover
/// </summary>
public static class TextCoverRenderer
{
    private const int MaxTitleLength = 80;
    private const int BaseFontSize = 32;
    private const int BaseWidth = 320;
    private const int HorizontalPadding = 60;

    // Tokyo Night-style background (#1a1b26)
    private static readonly double[] Background = [26, 27, 38];

    /// <summary>
    /// Renders the cover as PNG bytes
    /// </summary>
    /// <param name="title">Title text to render</param>
    /// <param name="size">Canvas size. The font scales with the width</param>
    /// <returns>Null when libvips could not draw it</returns>
    public static byte[]? RenderPng(string title, CoverImageSize size = CoverImageSize.Large)
    {
        var (width, height) = size.GetDimensions();
        var scale = (double) width / BaseWidth;

        try
        {
            var displayTitle = title.Length > MaxTitleLength ? title[..(MaxTitleLength - 3)] + "..." : title;
            var markupSafeTitle = SecurityElement.Escape(displayTitle) ?? string.Empty;
            var textMarkup = $"<span foreground=\"#ffffff\">{markupSafeTitle}</span>";
            var fontSize = (int) Math.Round(BaseFontSize * scale);

            using var rChannel = Image.Black(width, height) + Background[0];
            using var gChannel = Image.Black(width, height) + Background[1];
            using var bChannel = Image.Black(width, height) + Background[2];
            using var bg = rChannel.Bandjoin(gChannel).Bandjoin(bChannel).Cast(Enums.BandFormat.Uchar);
            using var bgSrgb = bg.Copy(interpretation: Enums.Interpretation.Srgb);
            using var bgAlpha = bgSrgb.Bandjoin(255.0);

            // White text on a transparent background
            using var textImg = Image.Text(textMarkup, font: $"Noto Serif CJK KR bold {fontSize}",
                width: width - (int) Math.Round(HorizontalPadding * scale), rgba: true, align: Enums.Align.Centre);

            var textX = Math.Max(0, (width - textImg.Width) / 2);
            var textY = Math.Max(0, (height - textImg.Height) / 2);

            // Place the text on a full canvas with transparent padding
            using var textPadded = textImg.Embed(textX, textY, width, height,
                extend: Enums.Extend.Background, background: [0, 0, 0, 0]);

            using var composed = bgAlpha.Composite2(textPadded, Enums.BlendMode.Over);
            using var final = composed.Flatten(background: Background);

            return final.PngsaveBuffer();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "[TextCoverRenderer] Failed to generate text cover for '{Title}'", title);
        }

        return null;
    }
}
