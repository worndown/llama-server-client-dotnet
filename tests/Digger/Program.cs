using System.Diagnostics.Contracts;
using System.Runtime.CompilerServices;
using LLamaServerClient;

namespace Digger;

internal class Program
{
    private static CancellationTokenSource cts = new ();
    private static LLamaServer? server;

    static async Task Main(string[] args)
    {
        Console.CancelKeyPress += Console_CancelKeyPress;

        try
        {
            server = await LLamaServer.ConnectAsync(cts.Token);
            CheckHealthResult check = await server.CheckHealthAsync();
            Console.WriteLine($"Health: {check.Success}");
            IReadOnlyList<Model> models = server.Models;
            PrintModels(models);

            await TestEmbeddingsAsync("Qwen3-VL-Embedding-2B");

        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Console.WriteLine(ex.ToString());
        }
        finally
        {
            if (server is not null)
            {
                await server.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static void PrintModels(IReadOnlyList<Model> models)
    {
        int width = models.Max(x => x.Id.Length);

        foreach (Model m in models)
        {
            Console.WriteLine($"{m.Id.PadRight(width)} {m.Status} {m.MaxContextLength:N0} {m.ContextLength:N0}");
        }
    }

    private static async Task TestEmbeddingsAsync(string modelId)
    {
        EmbeddingModel model = server?.Models.FirstOrDefault(x => x.Id == modelId) as EmbeddingModel ??
                               throw new ArgumentException("Embedding model not found.");

        if (model.Status != ModelStatus.Loaded && model.Status != ModelStatus.Sleeping)
        {
            await model.LoadAsync().ConfigureAwait(false);
        }

        // Single text overload
        EmbeddingResponse response = await model.EmbedAsync("The quick brown fox jumps over the lazy dog.").ConfigureAwait(false);
        Contract.Assert(response.Results.Count == 1);

        // Multiple text contents
        response = await model.EmbedAsync(["Quick brown fox", "Lazy dog", "Smart engineer"]).ConfigureAwait(false);
        Contract.Assert(response.Results.Count == 3);

        // Multi-modal 
        EmbeddingContent[] contents =
        [
            EmbeddingContent.Text("The quick brown fox jumps over the lazy dog."),
            EmbeddingContent.FromParts(EmbeddingPart.Video(await File.ReadAllBytesAsync(@"C:\Users\Vadim\Videos\Misc\test_5s.mp4"))),
            EmbeddingContent.FromParts(EmbeddingPart.Image(await File.ReadAllBytesAsync(@"D:\Exports\Sharing (1K)\_DSF0259.jpg"))),
            EmbeddingContent.FromParts(EmbeddingPart.Image(await File.ReadAllBytesAsync(@"D:\Exports\Sharing (1K)\fal_ai_000008-upscale-Edit.jpg"))),
            EmbeddingContent.FromParts(
                EmbeddingPart.Text("Photograph of green macaw parrot"),
                EmbeddingPart.Image(await File.ReadAllBytesAsync(@"D:\Exports\Sharing (1K)\5DM35616.jpg"))
                )
        ];

        EmbeddingRequest request = new EmbeddingRequest(contents);
        response = await model.EmbedAsync(request).ConfigureAwait(false);
        Contract.Assert(response.Results.Count == contents.Length);
    }

    private static void Console_CancelKeyPress(object? sender, ConsoleCancelEventArgs e)
    {
        e.Cancel = true;
        cts.Cancel();
    }
}
