using Kavita.Models.Entities.Enums;
using Kavita.Services.Images;
using Kavita.Services.Tests.Helpers;
using Image = NetVips.Image;

namespace Kavita.Services.Tests.Images;

[Collection(NetVipsGlobalStateCollection.Name)]
public class TextCoverRendererTests
{
    [Theory]
    [InlineData("[사마달] 흑천룡")]
    [InlineData("[검궁인]江湖百八計")]
    [InlineData("[서효원&이광주] 무검무존")]
    [InlineData("A <B> & C")]
    public void RenderPng_ShouldGenerateCover_ForNonLatinTitles(string title)
    {
        var bytes = TextCoverRenderer.RenderPng(title, CoverImageSize.Default);

        Assert.NotNull(bytes);
        using var image = Image.NewFromBuffer(bytes);
        var (width, height) = CoverImageSize.Default.GetDimensions();
        Assert.Equal(width, image.Width);
        Assert.Equal(height, image.Height);
    }

    [Fact]
    public void RenderPng_WorksWithUntrustedOperationsBlocked()
    {
        // Program.cs blocks untrusted libvips operations at startup
        NetVips.NetVips.BlockUntrusted = true;
        try
        {
            Assert.NotNull(TextCoverRenderer.RenderPng("[사마달] 흑천룡"));
        }
        finally
        {
            NetVips.NetVips.BlockUntrusted = false;
        }
    }
}
