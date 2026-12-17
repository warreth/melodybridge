namespace MelodyBridge.Infrastructure.Files;

/// <summary>
/// Moves a finished download out of a tool's folder into the playlist
/// folder: a name that never overwrites, and a copy fallback when the
/// two folders live on different filesystems (the CLI tools and MelodyBridge
/// often mount their folders separately).
/// </summary>
public static class FileMove
{
    /// <summary>A target path in the folder that never overwrites an existing file.</summary>
    public static string UniqueTarget(string outputDirectory, string basename)
    {
        var target = Path.Combine(outputDirectory, basename);
        if (!File.Exists(target)) return target;

        var name = Path.GetFileNameWithoutExtension(basename);
        var ext = Path.GetExtension(basename);
        for (var i = 2; ; i++)
        {
            target = Path.Combine(outputDirectory, $"{name} ({i}){ext}");
            if (!File.Exists(target)) return target;
        }
    }

    /// <summary>Moves across devices by copying to a unique temp file and deleting.</summary>
    public static void MoveAcrossDevices(string source, string target)
    {
        try
        {
            File.Move(source, target);
        }
        catch (IOException) when (File.Exists(source) && !File.Exists(target))
        {
            var directory = Path.GetDirectoryName(target) ?? ".";
            var temp = Path.Combine(directory, $".mb-move-{Guid.NewGuid():N}.tmp");
            try
            {
                File.Copy(source, temp, overwrite: false);
                File.Move(temp, target);
            }
            catch
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                throw;
            }
            File.Delete(source);
        }
    }

    /// <summary>
    /// Moves a file safely without overwriting an existing destination.
    /// When source and destination live on different filesystems, copies to a
    /// sibling temp file, verifies byte length and SHA-256 checksum match,
    /// atomically moves into place, and deletes the source only after verify.
    /// </summary>
    public static void MoveVerifiedAcrossDevices(string source, string target)
    {
        var dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        try
        {
            File.Move(source, target);
        }
        catch (IOException) when (File.Exists(source) && !File.Exists(target))
        {
            var temp = target + $".mb-move-{Guid.NewGuid():N}";
            try
            {
                File.Copy(source, temp, overwrite: false);
                var srcInfo = new FileInfo(source);
                var tmpInfo = new FileInfo(temp);
                if (srcInfo.Length != tmpInfo.Length
                    || !ComputeSha256(source).AsSpan().SequenceEqual(ComputeSha256(temp)))
                {
                    throw new IOException($"Verified copy mismatch moving '{source}' to '{target}'.");
                }
                File.Move(temp, target);
                File.Delete(source);
            }
            catch
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best effort */ }
                throw;
            }
        }
    }

    private static byte[] ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return System.Security.Cryptography.SHA256.HashData(stream);
    }
}
