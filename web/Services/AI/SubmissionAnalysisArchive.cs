using System.IO.Compression;
using System.Text;
using HomeworkPlatform.Web.Models.Domain;
using HomeworkPlatform.Web.Services.Files;

namespace HomeworkPlatform.Web.Services.AI;

internal sealed class SubmissionAnalysisArchive(SubmissionFileStore files)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly HashSet<string> TextExtensions = SubmissionFileStore.AllowedExtensions
        .Except([".zip", ".pdf", ".doc", ".docx"]).ToHashSet(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> GeneratedFolders = new(StringComparer.OrdinalIgnoreCase)
        { ".git", ".vs", ".venv", "bin", "obj", "node_modules", "vendor", "__pycache__", "dist" };
    private const int MaxFiles = 32;
    private const int MaxFileBytes = 64 * 1024;
    private const int MaxTotalBytes = 256 * 1024;

    internal record SourceFile(string Path, string Content);
    internal record Omission(string Path, string Reason);
    internal record Manifest(bool InventoryComplete, List<Omission> OmittedFiles);
    internal record Result(List<SourceFile> SourceFiles, Manifest SourceManifest);

    public static bool HasZip(Submission submission) => submission.StoredFileName != null &&
        string.Equals(Path.GetExtension(submission.OriginalFileName), ".zip", StringComparison.OrdinalIgnoreCase);

    public async Task<Result> ReadAsync(Submission submission, CancellationToken cancellationToken)
    {
        if (!HasZip(submission))
            throw new InvalidDataException("A ZIP attachment is required.");
        await using var input = files.OpenRead(submission.StoredFileName!) ??
            throw new FileNotFoundException("The submission file is missing.");
        if (input.Length > files.MaxBytes)
            throw new InvalidDataException("The submission archive exceeds its upload limit.");
        using var archive = new ZipArchive(input, ZipArchiveMode.Read);
        if (archive.Entries.Count is < 1 or > 2000)
            throw new InvalidDataException("The archive inventory exceeds its limit.");

        var result = new List<SourceFile>();
        var omissions = new List<Omission>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var remaining = MaxTotalBytes;
        var buffer = new byte[MaxFileBytes + 1];
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = entry.FullName.Replace('\\', '/').TrimEnd('/');
            var segments = path.Split('/');
            if (path.Length is < 1 or > 240 || path.Contains(':') || path.Any(char.IsControl)
                || segments.Any(segment => segment is "" or "." or "..")
                || ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new InvalidDataException("The archive contains an invalid source path.");
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue;
            if (!seen.Add(path))
                throw new InvalidDataException("The archive contains duplicate source paths.");
            if (segments.SkipLast(1).Any(GeneratedFolders.Contains))
            {
                omissions.Add(new(path, "generated_or_vendor"));
                continue;
            }
            if (!TextExtensions.Contains(Path.GetExtension(path)))
            {
                omissions.Add(new(path, "unsupported_type"));
                continue;
            }
            var limit = Math.Min(remaining, MaxFileBytes);
            if (result.Count >= MaxFiles || limit == 0 || entry.Length > limit)
            {
                omissions.Add(new(path, "size_limit"));
                continue;
            }
            try
            {
                await using var source = entry.Open();
                var count = await source.ReadAtLeastAsync(buffer.AsMemory(0, limit + 1), limit + 1, false, cancellationToken);
                if (count > limit)
                {
                    omissions.Add(new(path, "size_limit"));
                    continue;
                }
                var bomLength = buffer.AsSpan(0, count).StartsWith("\uFEFF"u8) ? 3 : 0;
                var text = Utf8.GetString(buffer, bomLength, count - bomLength)
                    .Replace("\r\n", "\n").Replace('\r', '\n');
                if (text.Any(c => char.IsControl(c) && c is not ('\t' or '\n')))
                    omissions.Add(new(path, "binary"));
                else if (string.IsNullOrWhiteSpace(text))
                    omissions.Add(new(path, "unreadable"));
                else
                {
                    result.Add(new(path, text));
                    remaining -= count;
                }
            }
            catch (DecoderFallbackException)
            {
                omissions.Add(new(path, "binary"));
            }
        }
        return new(result, new(true, omissions));
    }
}
