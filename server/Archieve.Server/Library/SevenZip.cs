using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Archieve.Server.Library;

/// <summary>A file in an archive, as 7-Zip lists it.</summary>
/// <param name="Name">As 7-Zip spells it, with "/".</param>
public record ArchiveEntry(string Name, long Size, uint? Crc, bool IsFolder, bool IsRefused);

/// <summary>What 7-Zip says about an archive.</summary>
/// <param name="Entries">In the order in which their content is unpacked.</param>
/// <param name="Dictionary">Bytes that unpacking needs for the largest dictionary, or the memory of PPMd.</param>
/// <param name="UnknownMethod">A packing method whose memory need is not known, null if there is none.</param>
public record ArchiveList(List<ArchiveEntry> Entries, long Dictionary, string? UnknownMethod);

/// <summary>7-Zip failed. What it said is in the message.</summary>
public class SevenZipException(string message) : Exception(message);

/// <summary>An archive lists more than the server reads into memory.</summary>
public class ArchiveTooLargeException() : Exception("The listing of an archive is too large.");

/// <summary>
/// Runs the program 7-Zip, which reads every archive, also those that SharpCompress cannot. File names reach it
/// as arguments or in list files, never through a shell.
/// </summary>
public partial class SevenZip
{
    // Of what 7-Zip writes to stderr, only the end is kept.
    private const int MaxErrors = 64 * 1024;

    // ZIPs do not say how much memory PPMd needs, this is the most their format allows.
    private const long ZipPpmdMemory = 256L << 20;

    private static readonly HashSet<string> Methods = new(StringComparer.OrdinalIgnoreCase)
    {
        "Copy", "Store", "LZMA", "LZMA2", "PPMd", "Deflate", "Deflate64", "BZip2", "zstd", "Delta", "Swap2", "Swap4",
        "BCJ", "BCJ2", "ARM", "ARM64", "ARMT", "PPC", "IA64", "SPARC", "RISCV",
    };

    private readonly string? _program;
    private readonly int _maxEntries;
    private readonly long _maxListing;

    /// <summary>Finds the program once.</summary>
    /// <param name="program">Path of the program. Null looks for "7zz", then "7z" in the PATH.</param>
    /// <param name="maxEntries">Most entries an archive may list.</param>
    /// <param name="maxListing">Most characters a listing may have.</param>
    public SevenZip(string? program, int maxEntries = 200_000, long maxListing = 200_000_000)
    {
        (_maxEntries, _maxListing) = (maxEntries, maxListing);
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var names = OperatingSystem.IsWindows() ? new[] { "7zz.exe", "7z.exe" } : ["7zz", "7z"];
        _program = program is { Length: > 0 }
            ? File.Exists(program) ? program : null
            : names.SelectMany(name => folders.Select(f => Path.Join(f, name))).FirstOrDefault(File.Exists);
    }

    public bool IsAvailable => _program is not null;

    public async Task<ArchiveList> ListAsync(string archive, CancellationToken ct)
    {
        var listing = new Listing(_maxEntries);
        await RunAsync(["l", "-slt", "-sccUTF-8", "-p", "--", archive], null, async output =>
        {
            using var reader = new StreamReader(output, Encoding.UTF8, leaveOpen: true);
            var buffer = new char[1 << 16];
            var line = new StringBuilder();
            long total = 0;
            while (await reader.ReadAsync(buffer, ct) is var read and > 0)
            {
                if ((total += read) > _maxListing)
                    throw new ArchiveTooLargeException();
                var start = 0;
                for (int end; (end = Array.IndexOf(buffer, '\n', start, read - start)) >= 0; start = end + 1)
                {
                    listing.Add(line.Append(buffer, start, end - start).ToString().TrimEnd('\r'));
                    line.Clear();
                }
                line.Append(buffer, start, read - start);
            }
            listing.Add(line.ToString().TrimEnd('\r'));
        }, ct);
        return listing.Finish();
    }

    /// <summary>Takes the output of "l -slt" line by line.</summary>
    private sealed class Listing(int maxEntries)
    {
        private readonly List<ArchiveEntry> _entries = [];
        private readonly Dictionary<string, string> _fields = [];
        private bool _isEntry;
        private long _dictionary;
        private string? _unknown;

        public void Add(string line)
        {
            if (line == "----------")
                _isEntry = true;
            else if (_isEntry && line.IndexOf(" =", StringComparison.Ordinal) is var at and > 0)
            {
                var key = line[..at];
                if (key == "Path")
                    AddEntry();
                var value = line.Length > at + 3 ? line[(at + 3)..] : "";
                _fields[key] = value;
                // Only the lines about methods of entries, a file could be called like one.
                if (key == "Method")
                    AddMethods(value);
            }
        }

        public ArchiveList Finish()
        {
            AddEntry();
            return new ArchiveList(_entries, _dictionary, _unknown);
        }

        // Such as "BCJ LZMA2:96m", "PPMD:o6:mem24" or "AES-256 Deflate".
        private void AddMethods(string value)
        {
            foreach (var parts in value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(m => m.Split(':')))
            {
                var name = parts[0];
                // Encryption is refused by the entry itself.
                if (name is "7zAES" or "ZipCrypto" or "StrongCrypto" || name.StartsWith("AES", StringComparison.Ordinal))
                    continue;
                if (!Methods.Contains(name))
                    _unknown ??= name;
                else if (name.StartsWith("LZMA", StringComparison.OrdinalIgnoreCase) && parts.Length > 1)
                    _dictionary = Math.Max(_dictionary, Bytes(parts[1]));
                else if (name.Equals("PPMd", StringComparison.OrdinalIgnoreCase))
                    _dictionary = Math.Max(_dictionary,
                        parts.FirstOrDefault(p => p.StartsWith("mem", StringComparison.Ordinal)) is { } memory
                            ? Bytes(memory[3..])
                            : ZipPpmdMemory);
            }
        }

        // "3000k" or "96m". Without a unit it is the exponent of two. 0 if it is no size, such as "eos".
        private static long Bytes(string size)
        {
            var unit = size is [.., var last] && char.IsAsciiLetter(last) ? last : ' ';
            if (!long.TryParse(unit == ' ' ? size : size[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                return 0;
            return unit switch
            {
                'b' => number,
                'k' => number << 10,
                'm' => number << 20,
                'g' => number << 30,
                _ => number < 40 ? 1L << (int)number : number,
            };
        }

        private void AddEntry()
        {
            if (!_fields.TryGetValue("Path", out var name))
                return;
            if (_entries.Count >= maxEntries)
                throw new ArchiveTooLargeException();
            var attributes = _fields.GetValueOrDefault("Attributes", "").Split(' ');
            var isFolder = _fields.GetValueOrDefault("Folder") == "+" || attributes[0].Contains('D');
            var size = long.TryParse(_fields.GetValueOrDefault("Size"), CultureInfo.InvariantCulture, out var s) ? s : 0;
            uint? crc = uint.TryParse(_fields.GetValueOrDefault("CRC"), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var c) ? c : null;
            var isRefused = _fields.GetValueOrDefault("Encrypted") == "+" || _fields.GetValueOrDefault("Anti") == "+"
                || attributes.Any(a => a.Length == 10 && a[0] == 'l');
            _entries.Add(new ArchiveEntry(name, size, crc, isFolder, isRefused));
            _fields.Clear();
        }
    }

    /// <summary>Unpacks nothing to disk: `read` gets the content of all files, one after the other.</summary>
    public Task ReadAllAsync(string archive, Func<Stream, Task> read, CancellationToken ct) =>
        RunAsync(["x", "-so", "-bsp0", "-p", "--", archive], null, read, ct);

    /// <summary>
    /// Unpacks the files that the list names into a folder, with their times and permissions. Without a list
    /// everything, also empty folders.
    /// </summary>
    public Task ExtractAsync(string archive, string? listFile, string target, CancellationToken ct)
    {
        string[] only = listFile is null ? [] : ["-i@" + listFile];
        return RunAsync(["x", "-o" + target, .. only, "-spd", "-scsUTF-8", "-y", "-bso0", "-bsp0", "-p", "--", archive], null, null, ct);
    }

    /// <summary>Packs the files that the list names, relative to `folder`, into a 7z or ZIP.</summary>
    public Task PackAsync(
        string folder, string listFile, string archive, PackSettings packing, int dictionaryMb, Action<double> progress,
        CancellationToken ct)
    {
        string[] method = archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? ["-tzip", $"-mx={packing.Level}", "-mm=Deflate", "-mcu=on", $"-mmt={packing.Threads}"]
            :
            [
                "-t7z", $"-mx={packing.Level}", $"-m0=lzma2:d={dictionaryMb}m:fb={packing.WordSize}",
                $"-ms={(packing.Solid ? "on" : "off")}", $"-mmt={packing.Threads}",
            ];
        return RunAsync(["a", .. method, "-spd", "-scsUTF-8", "-bso0", "-bsp1", "-y", archive, "@" + listFile], folder, async output =>
        {
            using var reader = new StreamReader(output, Encoding.UTF8, leaveOpen: true);
            var buffer = new char[256];
            var kept = "";
            while (await reader.ReadAsync(buffer, ct) is var read and > 0)
            {
                // A number can be cut in two.
                var seen = kept + new string(buffer, 0, read);
                if (Percent().Matches(seen) is [.., var last])
                    progress(int.Parse(last.Groups[1].Value, CultureInfo.InvariantCulture) / 100.0);
                kept = seen[^Math.Min(seen.Length, 8)..];
            }
        }, ct);
    }

    private async Task RunAsync(
        IEnumerable<string> arguments, string? workingFolder, Func<Stream, Task>? read, CancellationToken ct)
    {
        var start = new ProcessStartInfo(_program ?? throw new SevenZipException("7-Zip is missing."))
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingFolder ?? "",
        };
        // Names in UTF-8, whatever the server is set to.
        start.Environment["LC_ALL"] = "C.UTF-8";
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        ct.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Win32Exception e)
        {
            throw new SevenZipException(e.Message);
        }
        try
        {
            // The whole tree, also while nothing is waiting for the token.
            using var kill = ct.Register(() => process.Kill(entireProcessTree: true));
            // Nothing is ever typed in.
            process.StandardInput.Close();
            try
            {
                process.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException)
            {
                // It is over already.
            }
            var errors = TailAsync(process.StandardError, ct);
            if (read is not null)
                await read(process.StandardOutput.BaseStream);
            await process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, ct);
            await process.WaitForExitAsync(ct);
            if (process.ExitCode != 0)
                throw new SevenZipException($"7-Zip ended with {process.ExitCode}: {await errors}");
        }
        finally
        {
            // Cancelled or broken off.
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    // Reads all of it, so that 7-Zip never waits for a full pipe.
    private static async Task<string> TailAsync(StreamReader errors, CancellationToken ct)
    {
        var buffer = new char[4096];
        var tail = new StringBuilder();
        while (await errors.ReadAsync(buffer, ct) is var read and > 0)
        {
            tail.Append(buffer, 0, read);
            if (tail.Length > MaxErrors)
                tail.Remove(0, tail.Length - MaxErrors);
        }
        return tail.ToString();
    }

    [GeneratedRegex(@"(\d{1,3})%")]
    private static partial Regex Percent();
}
