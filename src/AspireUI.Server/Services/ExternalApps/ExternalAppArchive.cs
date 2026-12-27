using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace AspireUI.Server.Services.ExternalApps;

/// <summary>The archive of an upload: what may be in it, and how it becomes files.</summary>
public static class ExternalAppArchive
{
    private const int Megabyte = 1024 * 1024;
    private const int MaxEntries = 10_000;
    private const int MaxPath = 260;

    /// <summary>
    /// Unpacks into a folder that holds nothing yet. The problem, or null. Every entry becomes a plain file
    /// made here, so there is no link that a later entry could be written through.
    /// </summary>
    public static string? Unpack(Stream zip, string directory, int maxMb, Action<string> log)
    {
        var left = (long)maxMb * Megabyte;
        var root = Path.GetFullPath(directory);
        try
        {
            if (HasTooManyEntries(zip)) return $"The archive holds more than {MaxEntries} entries.";
            using var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
            if (archive.Entries.Count > MaxEntries) return $"The archive holds more than {MaxEntries} entries.";
            if (!archive.Entries.Any(e => e.FullName == "Dockerfile")) return "The archive needs a file named Dockerfile in its root.";
            Directory.CreateDirectory(root);
            var buffer = new byte[81920];
            foreach (var entry in archive.Entries)
            {
                var name = entry.FullName.Replace('\\', '/');
                if (NameProblem(name.EndsWith('/') ? name[..^1] : name) is { } problem) return problem;
                var mode = entry.ExternalAttributes >> 16;
                if ((mode & 0xF000) is not (0 or 0x8000 or 0x4000) || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                    return "The archive holds a link or a device. Only files and folders are taken.";

                var path = Path.GetFullPath(Path.Combine(root, name));
                if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return Leaves;
                if (name.EndsWith('/')) { Directory.CreateDirectory(path); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using (var from = entry.Open())
                using (var to = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                    for (int read; (read = from.Read(buffer)) > 0;)
                    {
                        // Counted here: the size an archive says it has is only a claim.
                        if ((left -= read) < 0) return TooLarge(maxMb);
                        to.Write(buffer, 0, read);
                    }
                if (!OperatingSystem.IsWindows() && (mode & 0x49) != 0)   // a script stays one that can be run
                    File.SetUnixFileMode(path, (UnixFileMode)0b111_101_101);
            }
            return null;
        }
        catch (InvalidDataException) { return "The body is not a ZIP archive that can be read."; }
        catch (IOException e) when (IsDiskFull(e)) { throw; }   // not the caller's fault
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            log($"external apps: an archive could not be unpacked: {e.Message}");
            return "The archive could not be unpacked: a name is there twice, or is none for a file here.";
        }
    }

    public static string TooLarge(int maxMb) => $"The archive is larger than the {maxMb} MB this token allows, packed or unpacked.";

    // ERROR_DISK_FULL and ERROR_HANDLE_DISK_FULL; elsewhere .NET hands on errno: ENOSPC, EDQUOT.
    public static bool IsDiskFull(IOException e) => OperatingSystem.IsWindows()
        ? e.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027) : e.HResult is 28 or 122;

    /// <summary>
    /// Walks the directory at the end of the archive without keeping anything. ZipArchive makes an object of each
    /// entry first, whatever number the archive claims, and 50 MB hold about a million empty ones.
    /// </summary>
    private static bool HasTooManyEntries(Stream zip)
    {
        const int endSize = 22, headerSize = 46;
        var tail = new byte[(int)Math.Min(zip.Length, endSize + ushort.MaxValue)];
        zip.Position = zip.Length - tail.Length;
        zip.ReadExactly(tail);
        zip.Position = 0;
        if (tail.Length < endSize) return false;   // no archive, which ZipArchive says
        var at = tail.AsSpan(0, tail.Length - endSize + 4).LastIndexOf("PK\x05\x06"u8);
        if (at < 0) return false;
        var end = tail.AsSpan(at);
        var start = BinaryPrimitives.ReadUInt32LittleEndian(end[16..]);
        // These values send ZipArchive to a second directory for very large archives, which this one never is.
        if (start == uint.MaxValue || BinaryPrimitives.ReadUInt16LittleEndian(end[4..]) == ushort.MaxValue
            || BinaryPrimitives.ReadUInt16LittleEndian(end[8..]) == ushort.MaxValue || BinaryPrimitives.ReadUInt16LittleEndian(end[10..]) == ushort.MaxValue) return true;

        var header = new byte[headerSize];
        var count = 0;
        for (long next = start; next + headerSize <= zip.Length;)
        {
            zip.Position = next;
            zip.ReadExactly(header);
            if (!header.AsSpan().StartsWith("PK\x01\x02"u8)) break;
            if (++count > MaxEntries) break;
            next += headerSize + BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(28)) + BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(30))
                + BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(32));
        }
        zip.Position = 0;
        return count > MaxEntries;
    }

    private const string Leaves = "The archive holds an entry that leaves its folder.";

    // What a name means depends on the system it is written on, so what is special on any of them is refused on all.
    private static string? NameProblem(string name)
    {
        if (name.Length is 0 or > MaxPath) return $"The archive holds an entry whose name is empty or longer than {MaxPath} characters.";
        if (name.StartsWith('/') || name.Contains(':') || name.Split('/').Contains("..")) return Leaves;
        foreach (var part in name.Split('/'))
        {
            if (part is "" or "." || part.EndsWith('.') || part.EndsWith(' ') || part.Any(char.IsControl)
                || Regex.IsMatch(part, @"\A(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(COM|LPT)[0-9¹²³])\s*(\.|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                return "The archive holds an entry whose name is reserved or is no plain name.";
            if (part.Equals(".git", StringComparison.OrdinalIgnoreCase)) return "The archive holds a .git folder. Leave it out.";
        }
        return null;
    }
}
