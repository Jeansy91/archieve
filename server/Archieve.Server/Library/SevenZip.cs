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
/// <param name="Dictionary">Bytes that unpacking needs for the largest dictionary.</param>
public record ArchiveList(List<ArchiveEntry> Entries, long Dictionary);

/// <summary>7-Zip failed. What it said is in the message.</summary>
public class SevenZipException(string message) : Exception(message);

/// <summary>
/// Runs the program 7-Zip, which reads every archive, also those that SharpCompress cannot. File names reach it
/// as arguments or in list files, never through a shell.
/// </summary>
public partial class SevenZip
{
    private readonly string? _program;

    /// <summary>Finds the program once.</summary>
    /// <param name="program">Path of the program. Null looks for "7zz", then "7z" in the PATH.</param>
    public SevenZip(string? program)
    {
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var names = OperatingSystem.IsWindows() ? new[] { "7zz.exe", "7z.exe" } : ["7zz", "7z"];
        _program = program is { Length: > 0 }
            ? File.Exists(program) ? program : null
            : names.SelectMany(name => folders.Select(f => Path.Join(f, name))).FirstOrDefault(File.Exists);
    }

    public bool IsAvailable => _program is not null;

    public async Task<ArchiveList> ListAsync(string archive, CancellationToken ct)
    {
        var text = "";
        await RunAsync(["l", "-slt", "-sccUTF-8", "-p", "--", archive], null, async output =>
        {
            using var reader = new StreamReader(output, Encoding.UTF8, leaveOpen: true);
            text = await reader.ReadToEndAsync(ct);
        }, ct);
        return Parse(text);
    }

    private static ArchiveList Parse(string text)
    {
        var entries = new List<ArchiveEntry>();
        var fields = new Dictionary<string, string>();
        var isEntry = false;
        foreach (var line in text.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            if (line == "----------")
                isEntry = true;
            else if (isEntry && line.IndexOf(" =", StringComparison.Ordinal) is var at and > 0)
            {
                var key = line[..at];
                if (key == "Path")
                    Add();
                fields[key] = line.Length > at + 3 ? line[(at + 3)..] : "";
            }
        }
        Add();

        // Only the lines about methods, a file could be called like one.
        var methods = string.Join('\n', text.Split('\n').Where(l => l.StartsWith("Method = ", StringComparison.Ordinal)));
        var dictionary = Dictionaries().Matches(methods).Select(m =>
        {
            var number = long.Parse(m.Groups["size"].Value, CultureInfo.InvariantCulture);
            return m.Groups["unit"].Value switch
            {
                "b" => number,
                "k" => number << 10,
                "m" => number << 20,
                "g" => number << 30,
                // Without a unit it is the exponent of two.
                _ => number < 40 ? 1L << (int)number : number,
            };
        }).DefaultIfEmpty(0).Max();
        return new ArchiveList(entries, dictionary);

        void Add()
        {
            if (!fields.TryGetValue("Path", out var name))
                return;
            var attributes = fields.GetValueOrDefault("Attributes", "").Split(' ');
            var isFolder = fields.GetValueOrDefault("Folder") == "+" || attributes[0].Contains('D');
            var size = long.TryParse(fields.GetValueOrDefault("Size"), CultureInfo.InvariantCulture, out var s) ? s : 0;
            uint? crc = uint.TryParse(fields.GetValueOrDefault("CRC"), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var c) ? c : null;
            var isRefused = fields.GetValueOrDefault("Encrypted") == "+" || fields.GetValueOrDefault("Anti") == "+"
                || attributes.Any(a => a.Length == 10 && a[0] == 'l');
            entries.Add(new ArchiveEntry(name, size, crc, isFolder, isRefused));
            fields.Clear();
        }
    }

    /// <summary>Unpacks nothing to disk: `read` gets the content of all files, one after the other.</summary>
    public Task ReadAllAsync(string archive, Func<Stream, Task> read, CancellationToken ct) =>
        RunAsync(["x", "-so", "-bsp0", "-p", "--", archive], null, read, ct);

    /// <summary>Unpacks the files that the list names into a folder, with their times and permissions.</summary>
    public Task ExtractAsync(string archive, string listFile, string target, CancellationToken ct) =>
        RunAsync(["x", "-o" + target, "-i@" + listFile, "-spd", "-scsUTF-8", "-y", "-bso0", "-bsp0", "-p", "--", archive], null, null, ct);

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
            var seen = "";
            while (await reader.ReadAsync(buffer, ct) is var read and > 0)
            {
                seen += new string(buffer, 0, read);
                if (Percent().Matches(seen) is [.., var last])
                    progress(int.Parse(last.Groups[1].Value, CultureInfo.InvariantCulture) / 100.0);
                seen = seen[^Math.Min(seen.Length, 8)..];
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
            var errors = process.StandardError.ReadToEndAsync(ct);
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

    [GeneratedRegex(@"(?<![A-Za-z])LZMA2?:(?<size>\d+)(?<unit>[bkmg])?", RegexOptions.CultureInvariant)]
    private static partial Regex Dictionaries();

    [GeneratedRegex(@"(\d{1,3})%")]
    private static partial Regex Percent();
}
