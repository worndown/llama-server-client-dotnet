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
            server = await LLamaServer.ConnectAsync();
            Model? model = server.Models.FirstOrDefault(x => x.Id == "Qwen3.8-27B");
            if (model is not null)
            {
                if (model.Status == ModelStatus.Loaded)
                {
                    await model.UnloadAsync(cts.Token).ConfigureAwait(false);
                    Console.WriteLine("Unloaded");
                }

                while (!cts.IsCancellationRequested)
                {
                    await model.LoadAsync(cts.Token).ConfigureAwait(false);
                    Console.WriteLine("Loaded");
                    await Task.Delay(TimeSpan.FromSeconds(1), cts.Token).ConfigureAwait(false);
                    await model.UnloadAsync(cts.Token).ConfigureAwait(false);
                    Console.WriteLine("Unloaded");
                }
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
