using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using Enkrateia.Core.Configuration;
using Enkrateia.Core.Ipc;
using Microsoft.Extensions.Logging;

namespace Enkrateia.Platform.Windows.Ipc;

/// <summary>
/// Privileged Named Pipe IPC server hosted by Enkrateia.Service with strict Windows PipeSecurity ACLs:
/// - NT AUTHORITY\SYSTEM: FullControl
/// - BUILTIN\Administrators: FullControl
/// - NT AUTHORITY\Authenticated Users: ReadWrite (allows interactive desktop UI to read countdown &amp; submit IDLE requests)
/// - Explicitly denies Anonymous / remote network logon SIDs.
/// </summary>
public sealed class NamedPipeIpcServer : IAsyncDisposable
{
    private const int MaxConcurrentPipeInstances = 16;

    private readonly string _pipeName;
    private readonly Func<IpcRequestEnvelope, CancellationToken, Task<IpcResponseEnvelope>> _handler;
    private readonly bool _applySystemPipeSecurityAcl;
    private readonly ILogger? _logger;

    private CancellationTokenSource? _cts;
    private Task[]? _workerTasks;

    public NamedPipeIpcServer(
        Func<IpcRequestEnvelope, CancellationToken, Task<IpcResponseEnvelope>> handler,
        string pipeName = EnkrateiaPaths.NamedPipeName,
        bool applySystemPipeSecurityAcl = true,
        ILogger? logger = null)
    {
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _pipeName = pipeName;
        _applySystemPipeSecurityAcl = applySystemPipeSecurityAcl;
        _logger = logger;
    }

    public void Start(CancellationToken externalToken = default)
    {
        if (_cts is not null)
        {
            return;
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        _workerTasks = new Task[6];
        for (int i = 0; i < _workerTasks.Length; i++)
        {
            _workerTasks[i] = Task.Run(() => RunAcceptLoopAsync(_cts.Token), CancellationToken.None);
        }

        _logger?.LogInformation("NamedPipeIpcServer started on \\\\.\\pipe\\{PipeName}.", _pipeName);
    }

    private async Task RunAcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream? serverStream = null;
            try
            {
                serverStream = CreateServerPipeStream();
                await serverStream.WaitForConnectionAsync(token).ConfigureAwait(false);

                IpcRequestEnvelope? request = await PipeFrameCodec
                    .ReadFrameAsync<IpcRequestEnvelope>(serverStream, token)
                    .ConfigureAwait(false);

                if (request is not null)
                {
                    IpcResponseEnvelope response;
                    try
                    {
                        response = await _handler(request, token).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogError(ex, "Unhandled error processing IPC command {Command}.", request.Command);
                        response = new IpcResponseEnvelope(false, ex.Message);
                    }

                    await PipeFrameCodec.WriteFrameAsync(serverStream, response, token).ConfigureAwait(false);
                    try
                    {
                        if (serverStream.IsConnected)
                        {
                            serverStream.WaitForPipeDrain();
                        }
                    }
                    catch
                    {
                    }
                }

                if (serverStream.IsConnected)
                {
                    serverStream.Disconnect();
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "NamedPipeIpcServer connection cycle transient exception.");
                try { await Task.Delay(100, token).ConfigureAwait(false); } catch { break; }
            }
            finally
            {
                if (serverStream is not null)
                {
                    await serverStream.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    private NamedPipeServerStream CreateServerPipeStream()
    {
        if (!_applySystemPipeSecurityAcl)
        {
            return new NamedPipeServerStream(
                _pipeName,
                PipeDirection.InOut,
                MaxConcurrentPipeInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);
        }

        var pipeSecurity = new PipeSecurity();

        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var authUsersSid = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
        var networkSid = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
        var anonymousSid = new SecurityIdentifier(WellKnownSidType.AnonymousSid, null);

        pipeSecurity.AddAccessRule(new PipeAccessRule(systemSid, PipeAccessRights.FullControl, AccessControlType.Allow));
        pipeSecurity.AddAccessRule(new PipeAccessRule(adminsSid, PipeAccessRights.FullControl, AccessControlType.Allow));
        pipeSecurity.AddAccessRule(new PipeAccessRule(
            authUsersSid,
            PipeAccessRights.ReadData | PipeAccessRights.WriteData | PipeAccessRights.Synchronize,
            AccessControlType.Allow));

        // Explicitly block remote network & anonymous pipe clients
        pipeSecurity.AddAccessRule(new PipeAccessRule(networkSid, PipeAccessRights.FullControl, AccessControlType.Deny));
        pipeSecurity.AddAccessRule(new PipeAccessRule(anonymousSid, PipeAccessRights.FullControl, AccessControlType.Deny));

        return NamedPipeServerStreamAcl.Create(
            _pipeName,
            PipeDirection.InOut,
            MaxConcurrentPipeInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 65536,
            outBufferSize: 65536,
            pipeSecurity);
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            if (_workerTasks is not null)
            {
                try { await Task.WhenAll(_workerTasks).ConfigureAwait(false); } catch { }
            }
            _cts.Dispose();
            _cts = null;
        }
    }
}
