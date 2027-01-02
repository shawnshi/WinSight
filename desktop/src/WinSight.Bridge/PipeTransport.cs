using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace WinSight.Bridge;

/// <summary>
/// Named-pipe transport. Access is limited to the current user's SID, and every connection must present the
/// per-session token in its first frame: a pipe name alone is not authentication.
/// </summary>
internal sealed class PipeTransport
{
    private const int MaxFrame = 1024 * 1024;
    private const int MaxConcurrentConnections = 4;
    private static readonly TimeSpan AuthHandshakeTimeout = TimeSpan.FromSeconds(5);

    internal static async Task<int> RunAsync(string pipeName, string token, Func<string, string, Task<string?>> dispatch, CancellationToken cancellationToken, Action<string>? onClientClosed = null)
    {
        var connectionGate = new SemaphoreSlim(MaxConcurrentConnections, MaxConcurrentConnections);
        var activeClients = new ConcurrentDictionary<long, Task>();
        long clientSeq = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await connectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            NamedPipeServerStream server;
            try
            {
                server = CreateServer(pipeName);
            }
            catch
            {
                connectionGate.Release();
                throw;
            }
            Log("pipe waiting: " + pipeName);
            try
            {
                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                server.Dispose();
                connectionGate.Release();
                break;
            }
            catch
            {
                server.Dispose();
                connectionGate.Release();
                throw;
            }
            Log("pipe client connected");
            long id = Interlocked.Increment(ref clientSeq);
            string sessionScope = $"pipe:{id}";
            var clientTask = Task.Run(() => HandleClientAsync(server, connectionGate, token, line => dispatch(line, sessionScope), cancellationToken, () => onClientClosed?.Invoke(sessionScope)), CancellationToken.None);
            activeClients[id] = clientTask;
            _ = clientTask.ContinueWith(_ => activeClients.TryRemove(id, out var _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        try { await Task.WhenAll([.. activeClients.Values]).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
        return 0;
    }

    private static async Task HandleClientAsync(
        NamedPipeServerStream server,
        SemaphoreSlim connectionGate,
        string token,
        Func<string, Task<string?>> dispatch,
        CancellationToken cancellationToken,
        Action? onClosed = null)
    {
        try
        {
            using (server)
            {
                var expectedBytes = Encoding.UTF8.GetBytes(token);
                var authenticated = false;
                while (server.IsConnected && !cancellationToken.IsCancellationRequested)
                {
                    string? frame;
                    try
                    {
                        if (!authenticated)
                        {
                            using var authCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                            authCts.CancelAfter(AuthHandshakeTimeout);
                            frame = await ReadFrameAsync(server, authCts.Token).ConfigureAwait(false);
                        }
                        else
                        {
                            frame = await ReadFrameAsync(server, cancellationToken).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) when (!authenticated && !cancellationToken.IsCancellationRequested)
                    {
                        Log("pipe client rejected: authentication handshake timed out");
                        try
                        {
                            using var writeCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                            await WriteFrameAsync(server, ErrorEnvelope("unauthorized", "Authentication handshake timed out."), writeCts.Token).ConfigureAwait(false);
                        }
                        catch { }
                        break;
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (InvalidDataException error)
                    {
                        await WriteFrameAsync(server, ErrorEnvelope("parse_error", error.Message), cancellationToken).ConfigureAwait(false);
                        break;
                    }
                    if (frame is null) break;
                    if (!authenticated)
                    {
                        var presentedBytes = Encoding.UTF8.GetBytes(frame.Trim());
                        if (!CryptographicOperations.FixedTimeEquals(presentedBytes, expectedBytes))
                        {
                            Log("pipe client rejected: token mismatch");
                            await WriteFrameAsync(server, ErrorEnvelope("unauthorized", "A valid session token is required."), cancellationToken).ConfigureAwait(false);
                            break;
                        }
                        authenticated = true;
                        await WriteFrameAsync(server, "{\"jsonrpc\":\"2.0\",\"id\":\"auth\",\"result\":{\"authenticated\":true}}", cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                    var reply = await dispatch(frame).ConfigureAwait(false);
                    if (reply is null) continue;   // notification: nothing to send back
                    await WriteFrameAsync(server, reply, cancellationToken).ConfigureAwait(false);
                }
                Log("pipe client disconnected");
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log("pipe client error: " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            try { onClosed?.Invoke(); } catch { }
            connectionGate.Release();
        }
    }

    private static NamedPipeServerStream CreateServer(string pipeName)
    {
        // CurrentUserOnly restricts the pipe to this user's SID at the kernel level, which is stronger than a
        // deny-everyone ACL and is the only combination the ACL overload accepts.
        _ = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("The current user has no SID.");
        return new NamedPipeServerStream(pipeName, PipeDirection.InOut, MaxConcurrentConnections,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    }

    private static async Task<string?> ReadFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        var read = await stream.ReadAtLeastAsync(header, 4, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        if (read == 0) return null;
        if (read != 4) throw new InvalidDataException("truncated frame header");
        var length = BitConverter.ToInt32(header, 0);
        if (length <= 0 || length > MaxFrame) throw new InvalidDataException($"frame length {length} is outside 1..{MaxFrame}");
        var payload = new byte[length];
        var filled = await stream.ReadAtLeastAsync(payload, length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        if (filled != length) throw new InvalidDataException("truncated frame body");
        return Encoding.UTF8.GetString(payload);
    }

    private static async Task WriteFrameAsync(Stream stream, string payload, CancellationToken cancellationToken)
    {
        var body = Encoding.UTF8.GetBytes(payload);
        if (body.Length > MaxFrame)
        {
            body = Encoding.UTF8.GetBytes(ErrorEnvelope("payload_too_large", $"Reply ({body.Length} bytes) exceeds the {MaxFrame}-byte frame limit."));
        }
        var header = BitConverter.GetBytes(body.Length);
        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        writeCts.CancelAfter(TimeSpan.FromSeconds(15));
        await stream.WriteAsync(header, writeCts.Token).ConfigureAwait(false);
        await stream.WriteAsync(body, writeCts.Token).ConfigureAwait(false);
        await stream.FlushAsync(writeCts.Token).ConfigureAwait(false);
    }

    private static string ErrorEnvelope(string code, string message) =>
        JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = (object?)null,
            error = new
            {
                code = -32000,
                message,
                data = new { category = code }
            }
        });

    private static void Log(string message) => Console.Error.WriteLine("[winsight-mcp] " + message);
}
