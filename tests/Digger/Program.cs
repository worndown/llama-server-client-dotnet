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

            Model? model = models.FirstOrDefault(x => x.Id == "meta/Llama-3.2-1B-Instruct");
            if (model is not null)
            {
                while (!cts.IsCancellationRequested)
                {
                    await model.LoadAsync(cts.Token).ConfigureAwait(false);
                    Console.WriteLine("Loaded");
                    await model.UnloadAsync(cts.Token).ConfigureAwait(false);
                    Console.WriteLine("Unloaded");
                }
            }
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
            server?.Dispose();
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

    private static void Console_CancelKeyPress(object? sender, ConsoleCancelEventArgs e)
    {
        e.Cancel = true;
        cts.Cancel();
    }
}
