using System.Buffers;
using ZstdSharp;

namespace Archieve.Server.Api;

/// <summary>
/// Sends a file from a byte on to its end, compressed with zstd if that is worth it. Nothing is written to disk.
/// HTTP ranges would count compressed bytes, so an interrupted download goes on by naming the byte of the file.
/// </summary>
public sealed class FileRest : IResult
{
    /// <summary>Fast enough not to slow down a gigabit network.</summary>
    private const int Level = 1;
    private const int BufferSize = 1 << 20;
    private const int SampleSize = 256 << 10;
    private const int SecondSampleAbove = 4 << 20;
    private const int MinSize = 1 << 10;
    private const double WorthIt = 0.95;

    private readonly FileStream _file;
    private readonly long _from;
    private readonly long _length;
    private readonly string _entityTag;
    private readonly bool _compress;

    private FileRest(FileStream file, long from, long length, string entityTag, bool compress)
    {
        _file = file;
        _from = from;
        _length = length;
        _entityTag = entityTag;
        _compress = compress;
    }

    /// <summary>Opens the file and tries on a sample whether compressing is worth it.</summary>
    /// <param name="length">The length the answer is meant to end at.</param>
    public static async Task<FileRest> OpenAsync(FileInfo file, long from, long length, string entityTag, CancellationToken ct)
    {
        var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, useAsync: true);
        try
        {
            return new FileRest(stream, from, length, entityTag, await ShrinksAsync(stream, from, length - from, ct));
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    public async Task ExecuteAsync(HttpContext http)
    {
        await using var file = _file;
        var response = http.Response;
        response.ContentType = "application/octet-stream";
        response.Headers.ETag = _entityTag;
        if (_compress)
            response.Headers.ContentEncoding = "zstd";
        else
            response.ContentLength = _length - _from;

        var ct = http.RequestAborted;
        // Only disposed after success, because that ends the frame: a cut off answer must not look complete.
        using var compressor = _compress ? new Compressor(Level) : null;
        var zstd = compressor is null ? null : new CompressionStream(response.Body, compressor);
        var target = zstd ?? response.Body;
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            file.Position = _from;
            for (var left = _length - _from; left > 0;)
            {
                var read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(left, BufferSize)), ct);
                if (read == 0)
                    throw new EndOfStreamException($"{file.Name} became shorter while it was sent.");
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
                left -= read;
            }
            if (zstd is not null)
                await zstd.DisposeAsync();
        }
        catch (Exception e)
        {
            // Ending normally would make the client take a part of the file for all of it.
            http.Abort();
            if (!ct.IsCancellationRequested && e is not OperationCanceledException)
                http.RequestServices.GetRequiredService<ILogger<FileRest>>().LogWarning(e, "A download was cut off.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Archives, videos and the like hardly get smaller. Their names do not say so reliably, their bytes do.</summary>
    private static async Task<bool> ShrinksAsync(FileStream file, long from, long rest, CancellationToken ct)
    {
        if (rest < MinSize)
            return false;
        using var compressor = new Compressor(Level);
        var buffer = ArrayPool<byte>.Shared.Rent(SampleSize);
        try
        {
            long input = 0, output = 0;
            long[] starts = rest > SecondSampleAbove ? [from, from + rest / 2] : [from];
            foreach (var start in starts)
            {
                file.Position = start;
                var wanted = (int)Math.Min(rest, SampleSize);
                var read = await file.ReadAtLeastAsync(buffer.AsMemory(0, wanted), wanted, throwOnEndOfStream: false, ct);
                input += read;
                output += compressor.Wrap(buffer.AsSpan(0, read)).Length;
            }
            return output <= input * WorthIt;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
