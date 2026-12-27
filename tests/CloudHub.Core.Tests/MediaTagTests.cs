using CloudHub.Core.Helpers;

namespace CloudHub.Core.Tests;

public class MediaTagTests
{
    private static Task<TrackInfo?> Read(byte[] data, int most = int.MaxValue) => MediaTags.ReadAsync((at, into, _) =>
    {
        var n = (int)Math.Min(Math.Min(into.Length, most), data.Length - at);
        data.AsMemory((int)at, n).CopyTo(into);
        return ValueTask.FromResult(n);
    }, data.Length);

    private static byte[] Sample(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Samples", name));

    [Theory]
    [InlineData("v3.mp3")]
    [InlineData("v4.mp3")]
    [InlineData("a.flac")]
    [InlineData("a.ogg")]
    [InlineData("a.opus")]
    [InlineData("a.m4a")]
    public async Task Names_come_out_of_every_kind_of_tag(string file)
    {
        var expected = new TrackInfo("Zomer", "Café Noir", "Één");
        Assert.Equal(expected, await Read(Sample(file)));
        // However the bytes arrive.
        Assert.Equal(expected, await Read(Sample(file), most: 7));
    }

    [Fact]
    public async Task The_old_tag_at_the_end_is_used_when_there_is_no_other() =>
        Assert.Equal(new TrackInfo("Zomer", "Café Noir", "Één"), await Read(Sample("v1.mp3")));

    [Fact]
    public async Task Damaged_or_missing_tags_are_no_tags()
    {
        Assert.Null(await Read([]));
        Assert.Null(await Read(new byte[5000]));
        foreach (var file in new[] { "v3.mp3", "a.flac", "a.ogg", "a.m4a" })
        {
            var data = Sample(file);
            // Every length cut short, and every early byte turned over: no exception and no endless loop.
            for (var n = 1; n < 400; n += 3) await Read(data[..Math.Min(n, data.Length)]);
            for (var n = 0; n < Math.Min(600, data.Length); n++) { var bad = (byte[])data.Clone(); bad[n] ^= 0xFF; await Read(bad); }
        }
    }
}

public class SvgSizeTests
{
    [Theory]
    [InlineData("""<svg width="120" height="80px"/>""", 120, 80)]
    [InlineData("""<?xml version="1.0"?><!DOCTYPE svg PUBLIC "x" "y"><svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 12"/>""", 24, 12)]
    [InlineData("""<svg width="100%" height="100%" viewBox="0,0,300,150"/>""", 300, 150)]
    [InlineData("""<svg width="1in" viewBox="0 0 2 1"/>""", 96, 48)]
    [InlineData("<svg/>", 512, 512)]
    [InlineData("not xml", 512, 512)]
    public void The_size_is_read_from_the_file(string svg, double width, double height) =>
        Assert.Equal((width, height), SvgSize.Of(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(svg))));
}
