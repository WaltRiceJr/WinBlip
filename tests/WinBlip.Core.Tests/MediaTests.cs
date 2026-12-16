using System.Buffers.Binary;
using System.Net;
using System.Text;
using Concentus;
using Concentus.Enums;
using WinBlip.Core.Bridge;
using WinBlip.Core.Model;
using WinBlip.Core.Services;
using WinBlip.Core.Wire;

namespace WinBlip.Core.Tests;

public class MediaTests
{
    [Fact]
    public async Task Demo_recording_has_real_audio_and_a_transparent_sticker()
    {
        await using var bridge = new BridgeClient(new DemoTransport());
        var thread = await bridge.ThreadAsync("theo@example.com", 30);
        var m = Assert.Single(thread, m => m.Audio == true);
        var path = Path.GetTempFileName();
        try
        {
            await using (var file = File.Create(path)) await bridge.FetchAttachmentAsync(m.Attachments![0].Id!, file);
            var clip = await AudioClip.ReadAsync(path, default);
            Assert.Equal(6, clip.Duration.TotalSeconds);
            var peaks = clip.Peaks(40);
            Assert.Equal(1, peaks.Max());
            Assert.True(peaks.Min() < 0.5);
            using var png = new MemoryStream();
            await bridge.FetchAttachmentAsync(Assert.Single(m.Stickers!).Attachment!.Id!, png);
            Assert.Equal(6, png.ToArray()[25]);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(".mp3")]
    [InlineData(".m4a")]
    public async Task Media_foundation_decodes_local_compressed_audio(string extension)
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}{extension}");
        try
        {
            NAudio.MediaFoundation.MediaFoundationApi.Startup();
            using var source = new NAudio.Wave.RawSourceWaveStream(new MemoryStream(new byte[44100 * 4]),
                new NAudio.Wave.WaveFormat(44100, 16, 2));
            if (extension == ".mp3") NAudio.Wave.MediaFoundationEncoder.EncodeToMp3(source, path, 128000);
            else NAudio.Wave.MediaFoundationEncoder.EncodeToAac(source, path, 128000);
            var clip = await AudioClip.ReadAsync(path, default);
            Assert.InRange(clip.Duration.TotalSeconds, 0.85, 1.25);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Caf_decodes_real_variable_length_opus_packets_and_rejects_truncation()
    {
        using var encoder = OpusCodecFactory.CreateEncoder(48000, 1, OpusApplication.OPUS_APPLICATION_AUDIO);
        var signal = Enumerable.Range(0, 960).Select(i => (short)(8000 * Math.Sin(i * 0.05))).ToArray();
        var packet = new byte[1500];
        int count = encoder.Encode(signal, 960, packet, packet.Length);
        using var caf = new MemoryStream();
        caf.Write("caff\0\x01\0\0"u8);
        void Chunk(string name, byte[] data)
        {
            caf.Write(Encoding.ASCII.GetBytes(name));
            Span<byte> length = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(length, data.Length);
            caf.Write(length); caf.Write(data);
        }
        byte[] desc = new byte[32];
        BinaryPrimitives.WriteDoubleBigEndian(desc, 48000);
        "opus"u8.CopyTo(desc.AsSpan(8));
        BinaryPrimitives.WriteInt32BigEndian(desc.AsSpan(20), 960);
        BinaryPrimitives.WriteInt32BigEndian(desc.AsSpan(24), 1);
        Chunk("desc", desc);
        Chunk("data", [0,0,0,0, .. packet[..count]]);
        byte[] table = new byte[24];
        table[7] = 1;
        Chunk("pakt", [.. table, (byte)(128 | count >> 7), (byte)(count & 127)]);
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, caf.ToArray());
            var clip = await AudioClip.ReadAsync(path, default);
            Assert.Equal(20, clip.Duration.TotalMilliseconds);
            Assert.Contains(clip.Pcm, b => b != 0);
            await File.WriteAllBytesAsync(path, caf.ToArray()[..^1]);
            await Assert.ThrowsAsync<InvalidDataException>(() => AudioClip.ReadAsync(path, default));
            await File.WriteAllTextAsync(path, "#EXTM3U\nhttps://example.com/stream");
            await Assert.ThrowsAsync<InvalidDataException>(() => AudioClip.ReadAsync(path, default));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Sticker_placement_is_bounded_and_changes_refresh_the_bubble()
    {
        var m = WireJson.Parse<WireMessage>("""
            {"id":1,"text":"hi","stickers":[{"guid":"A","attachment":{"id":"5","sticker":{"label":"Star"}},
              "placement":{"x":2,"y":-2,"scale":4,"rotation":0.785398}},{"guid":"A","attachment":{"id":"5","sticker":{}}}]}
            """u8);
        ThreadItem Row() => ThreadLayout.Build([m], new Conversation { Id = "demo" }, [], DateTime.Now).Single(i => !i.IsDivider);
        var row = Row();
        var placement = Assert.Single(row.Stickers).Placement!;
        Assert.True(placement.Valid);
        var box = placement.Fit(90, 40);
        Assert.InRange(box.Size, 28, 29);
        Assert.True(box.Left >= 0 && box.Top >= 0 && box.Left + box.Size <= 90);
        m.Stickers![0].Reaction = true;
        Assert.NotEqual(row.Signature, Row().Signature);
        m.Retracted = true;
        Assert.Empty(Row().Stickers);
    }

    [Theory]
    [InlineData("https://localhost/test")]
    [InlineData("https://user:pass@example.com/")]
    [InlineData("http://127.1/")]
    [InlineData("http://[::ffff:192.168.0.1]/")]
    [InlineData("http://[fc00::1]/")]
    [InlineData("http://169.254.169.254/")]
    [InlineData("https://10.1.1.1/")]
    [InlineData("file:///C:/demo")]
    [InlineData("https://example.com:9999/")]
    public void Local_and_credentialed_urls_are_rejected(string address) =>
        Assert.False(WebPreviews.Allowed(new Uri(address)));

    private sealed class Fixture(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request.RequestUri!));
        }
    }

    [Fact]
    public async Task Cards_follow_safe_redirects_resolve_relative_images_and_cache()
    {
        var fixture = new Fixture(uri => uri.AbsolutePath switch
        {
            "/" => new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("/news/item", UriKind.Relative) } },
            "/news/item" => new() { Content = new StringContent("""
                <title>Fallback</title><meta content="Tea &amp; coffee" property="og:title">
                <meta name="description" content="Read more"><meta property="og:image" content="art.png">
                """, Encoding.UTF8, "text/html") },
            "/news/art.png" => new() { Content = new ByteArrayContent([137,80,78,71,13,10,26,10]) },
            _ => throw new InvalidDataException()
        });
        using var client = new HttpClient(fixture);
        var previews = new WebPreviews(client);
        var card = await previews.GetAsync("https://example.org/");
        Assert.Equal("Tea & coffee", card?.Title);
        Assert.Equal("Read more", card!.Description);
        Assert.NotNull(card.Image);
        Assert.Same(card, await previews.GetAsync("https://example.org/#here"));
        Assert.Equal(3, fixture.Requests.Count);
    }

    [Fact]
    public async Task Private_redirect_never_reaches_the_network()
    {
        var fixture = new Fixture(_ => new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("http://192.168.1.1/") } });
        using var client = new HttpClient(fixture);
        Assert.Null(await new WebPreviews(client).GetAsync("https://example.org/"));
        Assert.Single(fixture.Requests);
    }
}
