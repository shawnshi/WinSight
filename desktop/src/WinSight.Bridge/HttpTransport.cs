using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

namespace WinSight.Bridge;

/// <summary>
/// Loopback-only HTTP transport. It is disabled unless explicitly requested, binds 127.0.0.1, requires the
/// session bearer token, and refuses any Origin that is not this machine's own loopback.
/// </summary>
internal sealed class HttpTransport
{
    private const int MaxBodyBytes = 1024 * 1024;
    private const int MaxConcurrentRequests = 16;
    private static readonly TimeSpan BodyReadTimeout = TimeSpan.FromSeconds(15);

    internal static async Task<int> RunAsync(int port, string token, Func<string, Task<string?>> dispatch, CancellationToken cancellationToken)
    {
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/mcp/");
        listener.Start();
        var concurrency = new SemaphoreSlim(MaxConcurrentRequests, MaxConcurrentRequests);
        var activeHandlers = new ConcurrentDictionary<long, Task>();
        long requestSeq = 0;
        Log($"http listening on 127.0.0.1:{port}/mcp (loopback only)");
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                if (!concurrency.Wait(0))
                {
                    _ = Task.Run(async () =>
                    {
                        try { await WriteErrorAsync(context.Response, 503, "busy", "Server is busy; too many concurrent requests.").WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
                    });
                    continue;
                }
                long reqId = Interlocked.Increment(ref requestSeq);
                var task = Task.Run(() => HandleAsync(context, port, token, dispatch, concurrency, cancellationToken), CancellationToken.None);
                activeHandlers[reqId] = task;
                _ = task.ContinueWith(_ => activeHandlers.TryRemove(reqId, out var _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        finally
        {
            listener.Stop();
            try { await Task.WhenAll([.. activeHandlers.Values]).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
            concurrency.Dispose();
        }
        return 0;
    }

    private static async Task HandleAsync(HttpListenerContext context, int port, string token, Func<string, Task<string?>> dispatch, SemaphoreSlim concurrency, CancellationToken cancellationToken)
    {
        try
        {
            var request = context.Request;
            var response = context.Response;
            Task RejectAsync(int status, string code, string message) => WriteErrorAsync(response, status, code, message);
            if (!string.Equals(request.HttpMethod, "POST", StringComparison.Ordinal))
            {
                await RejectAsync(405, "validation_error", "Only POST is allowed.").ConfigureAwait(false);
                return;
            }
            if (!OriginAllowed(request.Headers["Origin"], port))
            {
                await RejectAsync(403, "unauthorized", "Origin is not permitted.").ConfigureAwait(false);
                return;
            }
            var authorization = request.Headers["Authorization"];
            if (authorization is null || !authorization.StartsWith("Bearer ", StringComparison.Ordinal) ||
                !FixedEquals(authorization[7..], token))
            {
                await RejectAsync(401, "unauthorized", "A valid bearer token is required.").ConfigureAwait(false);
                return;
            }
            if (request.ContentLength64 > MaxBodyBytes)
            {
                await RejectAsync(413, "validation_error", "Request body exceeds 1 MiB.").ConfigureAwait(false);
                return;
            }
            byte[] rawBuffer;
            using (var ms = new MemoryStream())
            using (var bodyReadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                bodyReadCts.CancelAfter(BodyReadTimeout);
                var chunk = new byte[Math.Min(16384, MaxBodyBytes + 1)];
                int total = 0;
                int read;
                try
                {
                    while ((read = await request.InputStream.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, MaxBodyBytes + 1 - total)), bodyReadCts.Token).ConfigureAwait(false)) > 0)
                    {
                        total += read;
                        if (total > MaxBodyBytes)
                        {
                            await RejectAsync(413, "validation_error", "Request body exceeds 1 MiB.").ConfigureAwait(false);
                            return;
                        }
                        ms.Write(chunk, 0, read);
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    await RejectAsync(408, "timeout", "Request body read timed out.").ConfigureAwait(false);
                    return;
                }
                rawBuffer = ms.ToArray();
            }
            string body = Encoding.UTF8.GetString(rawBuffer);
            if (body.Length == 0)
            {
                await RejectAsync(400, "validation_error", "Empty or oversized body.").ConfigureAwait(false);
                return;
            }
            string? reply;
            try
            {
                reply = await dispatch(body).WaitAsync(TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                await WriteErrorAsync(response, 504, "timeout", "Request timed out.").ConfigureAwait(false);
                return;
            }
            if (reply is null) { await WriteAsync(response, 204, null).ConfigureAwait(false); return; }
            await WriteAsync(response, 200, reply).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Log("http handler failed: " + error.GetType().Name + ": " + error.Message);
            try { await WriteErrorAsync(context.Response, 500, "internal", "Internal server error.").ConfigureAwait(false); } catch { }
        }
        finally
        {
            concurrency.Release();
        }
    }

    private static Task WriteErrorAsync(HttpListenerResponse response, int status, string code, string message) =>
        WriteAsync(response, status, JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = (object?)null,
            error = new
            {
                code = status,
                message,
                data = new { category = code }
            }
        }));

    private static bool OriginAllowed(string? origin, int port)
    {
        if (string.IsNullOrEmpty(origin)) return true;   // non-browser client; the bearer token still applies
        return string.Equals(origin, $"http://127.0.0.1:{port}", StringComparison.OrdinalIgnoreCase);
    }

    private static bool FixedEquals(string left, string right)
    {
        var a = Encoding.UTF8.GetBytes(left);
        var b = Encoding.UTF8.GetBytes(right);
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static async Task WriteAsync(HttpListenerResponse response, int status, string? body)
    {
        response.StatusCode = status;
        response.ContentType = "application/json; charset=utf-8";
        if (body is null) { response.Close(); return; }
        var bytes = Encoding.UTF8.GetBytes(body);
        response.ContentLength64 = bytes.Length;
        using var writeCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await response.OutputStream.WriteAsync(bytes, writeCts.Token).ConfigureAwait(false);
        response.Close();
    }

    private static void Log(string message) => Console.Error.WriteLine("[winsight-mcp] " + message);
}
