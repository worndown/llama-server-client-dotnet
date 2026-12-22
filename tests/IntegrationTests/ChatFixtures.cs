using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using UglyToad.PdfPig;

namespace IntegrationTests;

public static partial class ChatFixtures
{
    public static string Text(string name) => File.ReadAllText(PathFor(name), Encoding.UTF8);

    public static void ValidateManifest()
    {
        using JsonDocument manifest = JsonDocument.Parse(Text("manifest.json"));
        foreach (JsonProperty fixture in manifest.RootElement.EnumerateObject())
        {
            Assert.IsTrue(new FileInfo(PathFor(fixture.Name)).Length > 0, $"Empty required fixture '{fixture.Name}'.");
            Assert.IsFalse(string.IsNullOrWhiteSpace(fixture.Value.GetProperty("mimeType").GetString()));
        }
    }

    public static DataContent Media(string name, bool useOverride = false)
    {
        using JsonDocument manifest = JsonDocument.Parse(Text("manifest.json"));
        string mime = manifest.RootElement.GetProperty(name).GetProperty("mimeType").GetString()!;
        string? variable = name switch
        {
            "red.png" => "IMAGE",
            "speech.wav" => "AUDIO",
            "video.mp4" => "VIDEO",
            _ => null
        };

        string? configured = useOverride && variable is not null ? Environment.GetEnvironmentVariable($"LLAMA_SERVER_CHAT_{variable}") : null;
        if (useOverride && string.IsNullOrWhiteSpace(configured) && variable is "AUDIO" or "VIDEO")
        {
            configured = Environment.GetEnvironmentVariable($"LLAMA_SERVER_TEST_{variable}");
        }

        string path = string.IsNullOrWhiteSpace(configured) ? PathFor(name) : configured;
        Assert.IsTrue(File.Exists(path), $"Missing configured fixture '{path}'.");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            mime = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".webp" => "image/webp",
                ".gif" => "image/gif",
                ".wav" => "audio/wav",
                ".mp3" => "audio/mpeg",
                ".m4a" => "audio/mp4",
                ".flac" => "audio/flac",
                ".ogg" => "audio/ogg",
                ".mp4" => "video/mp4",
                ".webm" => "video/webm",
                ".mov" => "video/quicktime",
                _ => throw new AssertFailedException("Unsupported fixture extension.")
            };
        }

        byte[] bytes = File.ReadAllBytes(path);
        Assert.IsTrue(bytes.Length > 0, $"Empty fixture '{path}'.");
        return new DataContent(bytes, mime);
    }

    public static UriContent Reference(string name, bool external = false)
    {
        DataContent data = Media(name);
        if (!external)
        {
            return new UriContent(
                new Uri($"data:{data.MediaType};base64,{Convert.ToBase64String(data.Data.Span)}"),
                data.MediaType);
        }

        string variable = "LLAMA_SERVER_CHAT_" + (name switch { "red.png" => "IMAGE", "speech.wav" => "AUDIO", _ => "VIDEO" }) + "_URI";
        string? configured = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(configured))
        {
            Assert.Inconclusive($"OMITTED: Set {variable} to a server-accessible HTTP(S) or file fixture URI.");
        }

        Assert.IsTrue(Uri.TryCreate(configured, UriKind.Absolute, out Uri? uri) && uri.Scheme is "http" or "https" or "file", $"Invalid {variable}.");
        return new UriContent(uri!, data.MediaType);
    }

    public static string DeclarationExcerpt()
    {
        using PdfDocument pdf = PdfDocument.Open(PathFor("document.pdf"));
        string text = string.Join(' ', pdf.GetPages().Select(page => UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor.ContentOrderTextExtractor.GetText(page)));
        string normalized = Normalize(text);
        Assert.IsTrue(normalized.Contains("july") && normalized.Contains("1776"), "The supplied PDF must contain the Declaration's known date.");
        Assert.IsTrue(normalized.Contains("declaration") && normalized.Contains("equal"), "The supplied PDF must contain the Declaration of Independence.");
        return text[..Math.Min(text.Length, 8000)];
    }

    public static string Normalize(string text) => Whitespace().Replace(Punctuation().Replace(text.ToLowerInvariant(), " "), " ").Trim();

    public static void Speech(string text)
    {
        using JsonDocument manifest = JsonDocument.Parse(Text("manifest.json"));
        string normalized = Normalize(text);
        int anchors = manifest.RootElement.GetProperty("speech.wav").GetProperty("anchors").EnumerateArray().Count(a => normalized.Contains(a.GetString()!));
        Assert.IsTrue(anchors >= 3, $"Expected at least three supplied speech anchors; found {anchors}: {text}");
    }

    public static void Mountain(string text)
    {
        string normalized = Normalize(text);
        Assert.IsTrue(normalized.Contains("snow"));
        Assert.IsTrue(normalized.Contains("mountain") || normalized.Contains("peak"));
        Assert.IsTrue(normalized.Contains("tree") || normalized.Contains("forest"));
    }

    private static string PathFor(string name)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
        Assert.IsTrue(File.Exists(path), $"Missing required fixture '{path}'.");
        return path;
    }

    [GeneratedRegex(@"[^\p{L}\p{N}\s]")]
    private static partial Regex Punctuation();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}