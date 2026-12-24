using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using LLamaServerClient.DTO;
using LLamaServerClient.Server.Launch;
using LLamaServerClient.Server.Process;
using LLamaServerClient.Transport;

namespace LLamaServerClient.Server;

public partial class LLamaServer
{
    private bool initialModelHasStatus;
    private ModelType? ownedModelType;
    private bool ownedSingleModel;

    /// <summary>
    /// Starts a local single-model server and returns an initialized client that owns its lifetime.
    /// </summary>
    /// <param name="parameters">Executable, model, connection and startup settings.</param>
    /// <param name="cancellationToken">Cancellation for startup only.</param>
    /// <returns>A client with resident model properties and an established event stream.</returns>
    /// <remarks>
    /// Use await using to wait for child and transport cleanup. Cancellation after success does not stop the server.
    /// Owned startup verifies local socket ownership on Windows and Linux; other platforms fail with an ownership diagnostic.
    /// A failed start finishes rollback before throwing. Cleanup budgets can extend the overall startup timeout.
    /// </remarks>
    /// <exception cref="ArgumentNullException">parameters is null.</exception>
    /// <exception cref="ArgumentException">Launch settings are invalid.</exception>
    /// <exception cref="IOException">A launch file or response stream is unavailable or invalid.</exception>
    /// <exception cref="System.ComponentModel.Win32Exception">The operating system cannot launch the executable.</exception>
    /// <exception cref="HttpRequestException">Health, discovery or SSE fails; unsuccessful responses retain their status code.</exception>
    /// <exception cref="JsonException">A required response is malformed or unusable.</exception>
    /// <exception cref="InvalidOperationException">The endpoint is occupied, ownership or readiness cannot be established, or the child exits.</exception>
    /// <exception cref="TimeoutException">The overall startup budget expires.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels startup.</exception>
    public static Task<LLamaServer> StartAsync(ModelParameters parameters, CancellationToken cancellationToken = default)
        => StartCoreAsync(parameters, cancellationToken);

    /// <summary>
    /// Starts a local router and returns an initialized client that owns its lifetime.
    /// </summary>
    /// <param name="parameters">Executable, preset, connection and startup settings.</param>
    /// <param name="cancellationToken">Cancellation for startup only.</param>
    /// <returns>A client with discovered models and an established event stream.</returns>
    /// <remarks>
    /// Preset models need not be resident. Use await using to wait for cleanup. Cancellation after success does not stop the router.
    /// Owned startup verifies local socket ownership on Windows and Linux; other platforms fail with an ownership diagnostic.
    /// A failed start finishes rollback before throwing. Cleanup budgets can extend the overall startup timeout.
    /// </remarks>
    /// <exception cref="ArgumentNullException">parameters is null.</exception>
    /// <exception cref="ArgumentException">Launch settings are invalid.</exception>
    /// <exception cref="IOException">A launch file or response stream is unavailable or invalid.</exception>
    /// <exception cref="System.ComponentModel.Win32Exception">The operating system cannot launch the executable.</exception>
    /// <exception cref="HttpRequestException">Health, discovery or SSE fails; unsuccessful responses retain their status code.</exception>
    /// <exception cref="JsonException">A required response is malformed or unusable.</exception>
    /// <exception cref="InvalidOperationException">The endpoint is occupied, ownership or role cannot be established, or the child exits.</exception>
    /// <exception cref="TimeoutException">The overall startup budget expires.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels startup.</exception>
    public static Task<LLamaServer> StartAsync(RouterParameters parameters, CancellationToken cancellationToken = default)
        => StartCoreAsync(parameters, cancellationToken);

    /// <summary>
    /// Injects startup boundaries for deterministic tests of the same factory used by both public overloads.
    /// </summary>
    internal static Task<LLamaServer> StartAsync(ServerParameters parameters, ServerStartupTestHooks hooks,
        CancellationToken cancellationToken = default) => StartCoreAsync(parameters, cancellationToken, hooks);

    private static async Task<LLamaServer> StartCoreAsync(ServerParameters parameters, CancellationToken cancellationToken,
        ServerStartupTestHooks? hooks = null)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        cancellationToken.ThrowIfCancellationRequested();
        ServerLaunchSpec spec = ServerLaunchSpecBuilder.Build(parameters);
        TimeProvider clock = hooks?.TimeProvider ?? TimeProvider.System;
        using CancellationTokenSource deadline = new(spec.StartupTimeout, clock);
        using CancellationTokenSource startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        string stage = "binding";
        IServerProcess? process = null;
        LLamaServer? server = null;
        Task? work = null;
        try
        {
            (hooks?.CheckBind ?? OwnedServerTransport.CheckBind)(spec);
            startup.Token.ThrowIfCancellationRequested();
            stage = "launch";

            // OS launch is synchronous. Always retain its result, even if cancellation arrives during launch.
            process = hooks?.CreateProcess is { } createProcess
                ? await createProcess(spec).ConfigureAwait(false)
                : await OwnedServerProcess.StartAsync(spec).ConfigureAwait(false);
            server = new LLamaServer(new ConnectionParameters { BaseUri = spec.BaseUri }, process,
                _ => hooks?.CreateClient is { } createClient
                    ? createClient(spec, process)
                    : OwnedServerTransport.Create(spec, process));
            server.ownedSingleModel = spec.Mode == ServerLaunchMode.Model;
            server.ownedModelType = spec.ModelKind switch
            {
                ServerModelKind.Embedding => ModelType.Embedding,
                ServerModelKind.Reranking => ModelType.Reranking,
                _ => null
            };
            if (hooks?.EventTiming is { } eventTiming)
            {
                server.timing = eventTiming;
            }

            ThrowStartupFailure();
            work = InitializeOwnedAsync();
            await Task.WhenAny(work, process.Exit, process.Failure).ConfigureAwait(false);
            ThrowStartupFailure();
            await work.ConfigureAwait(false);
            stage = "publication";
            hooks?.BeforePublication?.Invoke(server);
            ThrowStartupFailure();
            if (server.EventFailure is { } eventError)
            {
                ExceptionDispatchInfo.Capture(eventError).Throw();
            }

            if (server.ownedSingleModel && (server.Models.Count != 1 ||
                                            !server.Models[0].PropertiesInitialized || server.Models[0].Status is not (ModelStatus.Loaded or ModelStatus.Sleeping)))
            {
                throw new InvalidOperationException($"Owned single-model server lost resident readiness during publication at {spec.BaseUri}.");
            }

            server.PublishOwnedLifetime(process.Exit, process.Failure, cancellationToken, deadline.Token);
            return server;
        }
        catch (Exception error)
        {
            ExceptionDispatchInfo cause;
            try
            {
                ThrowStartupFailure();

                // HttpClient wraps connection-callback errors; retain the actionable ownership diagnostic.
                Exception underlying = error;
                while (underlying.InnerException is { } inner)
                {
                    underlying = inner;
                }

                cause = ExceptionDispatchInfo.Capture(underlying is ServerOwnershipException ? underlying : error);
            }
            catch (Exception classified)
            {
                cause = ExceptionDispatchInfo.Capture(classified);
            }

            await OwnedServerProcess.ObserveCompletionAsync(startup.CancelAsync(), "startup cancellation", process?.ChildId ?? 0)
                .ConfigureAwait(false);
            await OwnedServerProcess.ObserveCompletionAsync(work ?? Task.CompletedTask, "startup interruption", process?.ChildId ?? 0)
                .ConfigureAwait(false);
            if (server is not null)
            {
                await server.CleanupFailedInitializationAsync().ConfigureAwait(false);
            }
            else if (process is not null)
            {
                await OwnedServerProcess.ObserveCompletionAsync(process.StopAsync(rollback: true), "startup rollback", process.ChildId)
                    .ConfigureAwait(false);
            }

            cause.Throw();
            throw;
        }

        async Task InitializeOwnedAsync()
        {
            stage = "health";
            await server!.WaitForHealthAsync(spec, clock, startup.Token).ConfigureAwait(false);
            await server.InitializeAsync(startup.Token, spec.Mode, value => stage = value).ConfigureAwait(false);
        }

        void ThrowStartupFailure()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested)
            {
                throw new TimeoutException($"Server startup timed out during {stage} at {spec.BaseUri} after {spec.StartupTimeout}.");
            }

            if (process is null)
            {
                return;
            }

            if (GetProcessFailure(process.Exit, process.Failure, stage, spec.BaseUri) is { } failure)
            {
                ExceptionDispatchInfo.Capture(failure).Throw();
            }

            if (!process.IsAlive)
            {
                string exitCode = process.ExitCode is { } code ? $" with code {code}" : "";
                throw new InvalidOperationException($"Server process exited{exitCode} during {stage} at {spec.BaseUri}.");
            }
        }
    }

    private static bool IsBindingFailure(HttpRequestException error)
    {
        Exception? cause = error;
        while (cause is not null)
        {
            if (cause is SocketException { SocketErrorCode: SocketError.ConnectionRefused or SocketError.ConnectionReset })
            {
                return true;
            }

            cause = cause.InnerException;
        }

        return false;
    }

    /// <summary>
    /// Polls health without losing cancellation, transport or protocol errors to the public nonthrowing probe.
    /// </summary>
    private async Task WaitForHealthAsync(ServerLaunchSpec spec, TimeProvider clock, CancellationToken token)
    {
        TimeSpan delay = TimeSpan.FromMilliseconds(50);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            using CancellationTokenSource probeDeadline = new(TimeSpan.FromSeconds(2), clock);
            using CancellationTokenSource probe = CancellationTokenSource.CreateLinkedTokenSource(token, probeDeadline.Token);
            try
            {
                Response<StatusResponseDto> response = await this.client.SendWithResponseAsync<StatusResponseDto>(
                    HttpMethod.Get, "health", ensureSuccess: false, cancellationToken: probe.Token,
                    authenticate: spec.BaseUri.AbsolutePath != "/",
                    acceptStatus: status => status is HttpStatusCode.OK or HttpStatusCode.ServiceUnavailable).ConfigureAwait(false);
                if (response is { Status: HttpStatusCode.OK, Value: { Status: "ok", Error: null } })
                {
                    return;
                }

                if (response is not
                    {
                        Status: HttpStatusCode.ServiceUnavailable,
                        Value.Error: { Code: 503, Type: "unavailable_error" }
                    })
                {
                    throw new HttpRequestException($"Unexpected health response during startup at {spec.BaseUri} (HTTP {(int)response.Status}).",
                        null, response.Status);
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && probeDeadline.IsCancellationRequested)
            {
            }
            catch (HttpRequestException error) when (IsBindingFailure(error))
            {
            }

            await Task.Delay(delay, clock, token).ConfigureAwait(false);
            delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 500));
        }
    }
}