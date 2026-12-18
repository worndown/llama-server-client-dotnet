using LLamaServerClient;

namespace Digger;

internal class Program
{
    private static CancellationTokenSource cts = new CancellationTokenSource();
    private static LLamaServer? server;

    static async Task Main(string[] args)
    {
        Console.CancelKeyPress += Console_CancelKeyPress;

        try
        {
            server = new LLamaServer();
            await server.InitializeAsync(cts.Token).ConfigureAwait(false);
            IReadOnlyList<Model> models = server.GetModels();
            Model? model = models.FirstOrDefault(x => x.Id == "meta/Llama-3.2-1B-Instruct");

            while (!cts.IsCancellationRequested)
            {
                if (model is not null)
                {
                    await model.LoadAsync(cts.Token).ConfigureAwait(false);
                    await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                    await model.UnloadAsync(cts.Token).ConfigureAwait(false);
                }

                await Task.Delay(TimeSpan.FromSeconds(2), cts.Token).ConfigureAwait(false);
            }
        }
        catch (TaskCanceledException)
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

    private static void Console_CancelKeyPress(object? sender, ConsoleCancelEventArgs e)
    {
        e.Cancel = true;
        cts.Cancel();
    }
}
