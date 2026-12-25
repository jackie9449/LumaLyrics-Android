using System.Buffers;
using System.Buffers.Binary;
using System.Net.Http;
using Android.OS;
using LumaLyrics.Infrastructure;
using OperationCanceledException = System.OperationCanceledException;

namespace LumaLyrics.Android;

public sealed record FontPackDownloadProgress(bool IsRunning, int Finished, int Total, string? CurrentFont,
    long BytesReceived, long ExpectedBytes, string Message);

public sealed class AndroidFontPackDownloader(string dataRoot, AppLog log)
{
    private const int MinimumBytes = 16 * 1024;
    private const int MaximumBytes = 32 * 1024 * 1024;
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly object gate = new();
    private readonly Handler handler = new(Looper.MainLooper!);
    private CancellationTokenSource? active;
    private int notificationPending;
    private FontPackDownloadProgress progress = new(false, 0, 0, null, 0, 0, "");

    public event Action<FontPackDownloadProgress>? Changed;
    public FontPackDownloadProgress Progress => Volatile.Read(ref progress);

    private string DirectoryPath => AndroidOverlayFonts.FontPacksDirectory(dataRoot);
    private string FontPath(DownloadableFontSpec font) => Path.Combine(DirectoryPath, font.FileName);

    public (int Count, long Bytes) GetStats()
    {
        int count = 0;
        long bytes = 0;
        foreach (var font in AndroidOverlayFontCatalog.Downloadable)
        {
            long size = ValidFontLength(FontPath(font));
            if (size == 0) continue;
            count++;
            bytes += size;
        }
        return (count, bytes);
    }

    public bool StartDownloadAll() => Start(AndroidOverlayFontCatalog.Downloadable);

    public bool StartDownloadLanguage(string languageTag) =>
        Start(AndroidOverlayFontCatalog.GetDownloadableForLanguage(languageTag));

    public bool StartDownloadSingle(string fontId, Action<string>? onCompleted = null) =>
        AndroidOverlayFontCatalog.FindDownloadable(fontId) is { } font && Start([font], onCompleted);

    private bool Start(IReadOnlyList<DownloadableFontSpec> fonts, Action<string>? onCompleted = null)
    {
        lock (gate)
        {
            if (active is not null || fonts.Count == 0) return false;
            var job = active = new CancellationTokenSource();
            Publish(new(true, 0, fonts.Count, null, 0, 0, "准备下载…"));
            _ = Task.Run(() => RunAsync(fonts, job, onCompleted));
            return true;
        }
    }

    public void Cancel()
    {
        lock (gate) active?.Cancel();
    }

    public void ClearAll()
    {
        lock (gate)
        {
            // Cancel before deleting so an in-flight download cannot publish after cleanup.
            active?.Cancel();
            bool failed = false;
            foreach (var font in AndroidOverlayFontCatalog.Downloadable)
            {
                try { File.Delete(FontPath(font)); }
                catch (DirectoryNotFoundException) { }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    failed = true;
                    log.Warn("AndroidFonts", $"Could not clear {font.Id}.", e);
                }
            }
            AndroidOverlayFonts.InvalidateCache();
            Publish(Progress with { Message = failed ? "部分扩展字体未能清理" : "已清理扩展字体" });
        }
    }

    private async Task RunAsync(IReadOnlyList<DownloadableFontSpec> fonts, CancellationTokenSource job,
        Action<string>? onCompleted)
    {
        var token = job.Token;
        int finished = 0, failed = 0;
        string message = "扩展字体已下载";
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            foreach (var font in fonts)
            {
                token.ThrowIfCancellationRequested();
                if (ValidFontLength(FontPath(font)) == 0)
                {
                    Publish(new(true, finished, fonts.Count, font.Name, 0, font.ApproxBytes, $"正在下载 {font.Name}"));
                    if (!await DownloadAsync(font, finished, fonts.Count, token).ConfigureAwait(false)) failed++;
                }
                finished++;
            }
            if (failed > 0) message = $"{failed} 款字体下载失败，可重试";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            message = "下载已取消";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Warn("AndroidFonts", "Could not access the font pack directory.", e);
            message = "无法写入扩展字体";
        }
        finally
        {
            lock (gate)
            {
                bool apply = !token.IsCancellationRequested && failed == 0 && finished == fonts.Count;
                active = null;
                job.Dispose();
                Publish(new(false, finished, fonts.Count, null, 0, 0, message));
                if (apply && onCompleted is not null)
                    handler.Post(() => { if (ValidFontLength(FontPath(fonts[0])) > 0) onCompleted(fonts[0].Id); });
            }
        }
    }

    private async Task<bool> DownloadAsync(DownloadableFontSpec font, int finished, int total, CancellationToken token)
    {
        string target = FontPath(font);
        string temporary = target + ".tmp";
        foreach (string url in AndroidOverlayFontCatalog.BuildMirrorUrls(font))
        {
            token.ThrowIfCancellationRequested();
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, attempt.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                long? length = response.Content.Headers.ContentLength;
                if (length is < MinimumBytes or > MaximumBytes) throw new InvalidDataException("Unexpected font file size.");
                await using (var output = File.Create(temporary))
                await using (var input = await response.Content.ReadAsStreamAsync(attempt.Token).ConfigureAwait(false))
                {
                    var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
                    try
                    {
                    long lastReport = System.Environment.TickCount64;
                    int read;
                    while ((read = await input.ReadAsync(buffer.AsMemory(0, 64 * 1024), attempt.Token).ConfigureAwait(false)) > 0)
                    {
                        if (output.Length + read > MaximumBytes) throw new InvalidDataException("Font file is too large.");
                        await output.WriteAsync(buffer.AsMemory(0, read), attempt.Token).ConfigureAwait(false);
                        if (System.Environment.TickCount64 - lastReport < 150) continue;
                        lastReport = System.Environment.TickCount64;
                        Publish(new(true, finished, total, font.Name, output.Length, length ?? font.ApproxBytes, $"正在下载 {font.Name}"));
                    }
                    }
                    finally { ArrayPool<byte>.Shared.Return(buffer); }
                    if (length is long expected && output.Length != expected)
                        throw new InvalidDataException("Incomplete font download.");
                }
                if (ValidFontLength(temporary) == 0) throw new InvalidDataException("Invalid font file.");
                lock (gate)
                {
                    token.ThrowIfCancellationRequested();
                    File.Move(temporary, target, overwrite: true);
                    AndroidOverlayFonts.InvalidateCache();
                }
                return true;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                log.Warn("AndroidFonts", $"Font mirror timed out for {font.Id}.");
            }
            catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException)
            {
                log.Warn("AndroidFonts", $"Font mirror failed for {font.Id}.", e);
            }
            finally
            {
                try { File.Delete(temporary); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { log.Warn("AndroidFonts", "Could not remove a partial font download.", e); }
            }
        }
        return false;
    }

    private void Publish(FontPackDownloadProgress state)
    {
        if (state == Progress) return;
        Volatile.Write(ref progress, state);
        if (Interlocked.Exchange(ref notificationPending, 1) != 0) return;
        handler.Post(() =>
        {
            Interlocked.Exchange(ref notificationPending, 0);
            Changed?.Invoke(Progress);
        });
    }

    internal static long ValidFontLength(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            long length = file.Length;
            if (length is < MinimumBytes or > MaximumBytes) return 0;
            Span<byte> header = stackalloc byte[4];
            file.ReadExactly(header);
            return BinaryPrimitives.ReadUInt32BigEndian(header) == 0x00010000 ||
                header.SequenceEqual("OTTO"u8) || header.SequenceEqual("true"u8) ? length : 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }
}
