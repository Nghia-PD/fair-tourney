using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Amazon.BedrockRuntime;

namespace Screenshots;

/// <summary>
/// Pure parsing used by <see cref="ProcessMessageAsync"/>: the S3 event, the object key, the content type and the model's reply. No I/O lives here.
/// </summary>
public partial class ProcessScreenshotChunkFunction
{
    /// <summary>
    /// Returns the bucket and (URL-decoded) key of each S3 record, or null for a message without Records.
    /// S3 sends an s3:TestEvent, with no Records, whenever the bucket notification is saved.
    /// </summary>
    internal static IReadOnlyList<(string Bucket, string Key)>? ReadS3Objects(string messageBody)
    {
        using var body = JsonDocument.Parse(messageBody);
        if (!body.RootElement.TryGetProperty("Records", out var records))
            return null;

        return records.EnumerateArray()
            .Select(record =>
            {
                var s3 = record.GetProperty("s3");
                var bucket = s3.GetProperty("bucket").GetProperty("name").GetString()!;
                // Object keys are URL-encoded in S3 event messages.
                var key = WebUtility.UrlDecode(s3.GetProperty("object").GetProperty("key").GetString()!);
                return (bucket, key);
            })
            .ToList();
    }

    internal static bool TryParseScreenshotKey(string key, out Guid sessionId, out int chunkIndex)
    {
        sessionId = Guid.Empty;
        chunkIndex = 0;

        // The regex only checks the shape, so a malformed GUID (e.g. 36 dashes) or an int overflow is still possible.
        var match = ScreenshotKeyRegex().Match(key);
        return match.Success
            && Guid.TryParse(match.Groups["sessionId"].Value, out sessionId)
            && int.TryParse(match.Groups["chunkIndex"].Value, out chunkIndex);
    }

    // Matches the key written by UploadScreenshotChunkCommandHandler: screenshots/{sessionId}/chunk_{index:D4}
    [GeneratedRegex(@"^screenshots/(?<sessionId>[0-9a-fA-F-]{36})/chunk_(?<chunkIndex>\d+)$")]
    private static partial Regex ScreenshotKeyRegex();

    internal static ImageFormat ToImageFormat(string? contentType) =>
        contentType?.Split(';')[0].Trim().ToLowerInvariant() switch
        {
            "image/png" => ImageFormat.Png,
            "image/jpeg" => ImageFormat.Jpeg,
            "image/webp" => ImageFormat.Webp,
            _ => throw new InvalidOperationException($"Unsupported screenshot content type: {contentType}")
        };

    /// <summary>
    /// The model is asked for bare JSON but may wrap it in a ```json fence or add prose, so read from the first '{' to the last '}'.
    /// Throws on a malformed reply, so the message is retried (and eventually dead-lettered).
    /// </summary>
    internal static ModelVerdict ParseVerdict(string text, string key)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end < start)
            throw new InvalidOperationException($"Model reply for {key} contains no JSON object: {text}");

        try
        {
            return JsonSerializer.Deserialize<ModelVerdict>(text[start..(end + 1)], JsonOptions)
                ?? throw new InvalidOperationException($"Model reply for {key} is JSON null.");
        }
        catch (JsonException e)
        {
            throw new InvalidOperationException($"Model reply for {key} is not valid verdict JSON: {text}", e);
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal sealed record ModelVerdict(string? Verdict, decimal Confidence, string[]? Reasons);
}
