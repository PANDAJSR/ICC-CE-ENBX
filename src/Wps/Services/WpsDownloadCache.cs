using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace ICC.CE.ENBX.Wps.Services;

internal sealed class WpsDownloadCache
{
    private readonly string _directory;
    private readonly string _target;
    private readonly string _receiptPath;
    private readonly string _version;
    private readonly long _size;
    private readonly string _sha256;
    private readonly string _sha1;

    private sealed record Receipt(string RelativePath, string Version, long Size, string Sha256, string Sha1);

    public WpsDownloadCache(string directory, string name, string version, long size, string sha256, string sha1)
    {
        _directory = directory;
        _target = Path.Combine(directory, name);
        _receiptPath = Path.Combine(directory, ".download.json");
        _version = version;
        _size = size;
        _sha256 = sha256;
        _sha1 = sha1;
    }

    public async Task<string?> FindAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var receipt = JsonSerializer.Deserialize<Receipt>(await File.ReadAllTextAsync(_receiptPath, ct));
            // The receipt records the last successfully downloaded cloud revision. Do not
            // reopen/overwrite its bytes: Office may hold an exclusive lock or have local edits.
            if (receipt != null)
            {
                if (!SameRevision(receipt) || string.IsNullOrWhiteSpace(receipt.RelativePath)) return null;
                var path = Path.GetFullPath(Path.Combine(_directory, receipt.RelativePath));
                if (path.StartsWith(Path.GetFullPath(_directory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && File.Exists(path))
                    return path;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }

        // Migrate downloads created before receipts were introduced, including version subdirectories.
        var legacy = Path.Combine(_directory, WpsApiClient.SafeName(_version), Path.GetFileName(_target));
        foreach (var path in new[] { _target, legacy }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(path) || _sha256.Length == 0 && _sha1.Length == 0) continue;
            try
            {
                await using var input = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 81920, true);
                if (_size >= 0 && input.Length != _size) continue;
                var hash = _sha256.Length > 0 ? await SHA256.HashDataAsync(input, ct) : await SHA1.HashDataAsync(input, ct);
                if (!Convert.ToHexString(hash).Equals(_sha256.Length > 0 ? _sha256 : _sha1, StringComparison.OrdinalIgnoreCase)) continue;
                Save(path);
                return path;
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 && path == legacy && _version.Length > 0)
            {
                // The old layout published validated files under their cloud version. If
                // Office locks the bytes, that directory and size still identify the revision.
                if (_size >= 0 && new FileInfo(path).Length != _size) continue;
                Save(path);
                return path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    private bool SameRevision(Receipt receipt)
    {
        if (_version.Length == 0 && _sha256.Length == 0 && _sha1.Length == 0) return false;
        return receipt.Version == _version && receipt.Size == _size &&
            string.Equals(receipt.Sha256, _sha256, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(receipt.Sha1, _sha1, StringComparison.OrdinalIgnoreCase);
    }

    public string Publish(string temporary)
    {
        var target = _target;
        try { File.Move(temporary, target, true); }
        catch (Exception ex) when (File.Exists(target) &&
            (ex is UnauthorizedAccessException || ex is IOException io && (io.HResult & 0xffff) is 5 or 32 or 33))
        {
            // PowerPoint/WPS can deny replacement while displaying the old revision.
            // Keep it intact and publish the new bytes under a distinct, readable name.
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            var stem = Path.GetFileNameWithoutExtension(target);
            var extension = Path.GetExtension(target);
            for (var attempt = 0; ; attempt++)
            {
                target = Path.Combine(_directory, $"{stem}_{stamp}{(attempt == 0 ? "" : "_" + attempt)}{extension}");
                try { File.Move(temporary, target); break; }
                catch (IOException) when (File.Exists(target) && attempt < 100) { }
            }
        }
        Save(target);
        return target;
    }

    private void Save(string path)
    {
        var temporary = _receiptPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(new Receipt(Path.GetRelativePath(_directory, path), _version, _size, _sha256, _sha1)));
            File.Move(temporary, _receiptPath, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
