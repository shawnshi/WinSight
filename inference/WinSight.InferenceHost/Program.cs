using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;

namespace WinSight.InferenceHost;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static int Main(string[] args)
    {
        try
        {
            if (args is ["--qualify-probe", var qualifyRequestPath, var qualifyResultPath])
            {
                return RunQualifyProbe(qualifyRequestPath, qualifyResultPath);
            }
            if (args is ["--preview-stdio"])
            {
                return RunPreviewStdio();
            }
            if (args is ["--image-stdio"])
            {
                return RunImageStdio(null);
            }
            if (args is ["--image-stdio", "--ocr-workers", var rawWorkers])
            {
                if (!int.TryParse(rawWorkers, out int parsedWorkers) || parsedWorkers is < 1 or > 4)
                    throw new ArgumentException("--ocr-workers must be an integer in 1..4.");
                return RunImageStdio(parsedWorkers);
            }
            if (args.Length > 0 && args[0] is "extract-media" or "render-pdf-page" or "render-presentation-page" or "render-raster-preview" or "render-word-page" or "render-excel-page" or "navigate-office" or "render-presentation" or "extract-legacy-text" or "inspect-image" or "inspect-media" or "extract-soundtrack")
            {
                return RunMediaCliCommand(args);
            }
            if (args.Contains("--stdio", StringComparer.Ordinal))
            {
                return RunStdioServer(args);
            }
            if (args is ["embed-tokens", var textModelRoot, var fixturePath, var reportDirectory])
            {
                return RunEmbedTokens(textModelRoot, fixturePath, reportDirectory);
            }
            if (args is ["inspect", var modelRoot])
            {
                return RunInspectModel(modelRoot);
            }
            if (args.Length != 0 && args[0] != "environment")
            {
                throw new ArgumentException("Usage: --stdio --models DIR --manifest FILE [--text-only] [--device auto|discrete-gpu|npu|gpu|cpu] | environment | inspect <model-dir> | embed-tokens <model-dir> <fixture.json> <report-dir> | extract-media ABSOLUTE_REQUEST_JSON | inspect-media ABSOLUTE_REQUEST_JSON | inspect-image ABSOLUTE_REQUEST_JSON | extract-legacy-text ABSOLUTE_REQUEST_JSON | extract-soundtrack ABSOLUTE_REQUEST_JSON | render-pdf-page ABSOLUTE_REQUEST_JSON");
            }

            return RunEnvironmentCommand();
        }
        catch (Exception error)
        {
            // CLI boundary: preserve the actual failure and exit nonzero; never pretend it was no data.
            if (!(args.Length > 0 && args[0] is "extract-media" or "inspect-media" or "extract-soundtrack") && args.Contains("--stdio", StringComparer.Ordinal) && error is ArgumentException)
                Console.WriteLine(JsonSerializer.Serialize(new { ready = false, protocol = 1, error = error.Message }));
            Console.Error.WriteLine(JsonSerializer.Serialize(new
            {
                ok = false, error = error.GetType().FullName, message = error.Message,
                hresult = $"0x{error.HResult:X8}"
            }, JsonOptions));
            return 1;
        }
    }

    // Isolate heavy sub-commands behind NoInlining boundaries so --preview-stdio does not JIT-load ONNX/WinML/Media types on startup.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunQualifyProbe(string qualifyRequestPath, string qualifyResultPath)
        => EpQualificationChild.Run(qualifyRequestPath, qualifyResultPath);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunPreviewStdio()
        => PreviewServer.Run();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunImageStdio(int? maxOcrWorkers)
        => WarmImageServer.Run(maxOcrWorkers);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunMediaCliCommand(string[] args)
    {
        if (args[0] == "extract-media")
        {
            if (args is not [_, var requestPath])
                throw new ArgumentException("Usage: extract-media ABSOLUTE_REQUEST_JSON");
            var result = NativeMediaCommand.RunRequestFileAsync(requestPath).GetAwaiter().GetResult();
            Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            return 0;
        }
        if (args[0] == "render-pdf-page")
        {
            if (args is not [_, var requestPath]) throw new ArgumentException("Usage: render-pdf-page ABSOLUTE_REQUEST_JSON");
            var result = NativeMediaCommand.RenderPdfPageRequestAsync(requestPath).GetAwaiter().GetResult();
            Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            return 0;
        }
        if (args[0] is "render-presentation-page" or "render-raster-preview" or "render-word-page" or "render-excel-page")
        {
            if (args is not [var command, var path]) throw new ArgumentException("Use command ABSOLUTE_REQUEST_JSON");
            object result = command switch
            {
                "render-presentation-page" => NativeMediaCommand.RenderPresentationPageRequestAsync(path).GetAwaiter().GetResult(),
                "render-word-page" => NativeMediaCommand.RenderWordPageRequestAsync(path).GetAwaiter().GetResult(),
                "render-excel-page" => NativeMediaCommand.RenderExcelPageRequestAsync(path).GetAwaiter().GetResult(),
                _ => NativeMediaCommand.RenderRasterPreviewAsync(path).GetAwaiter().GetResult()
            };
            Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            return 0;
        }
        if (args[0] == "navigate-office")
        {
            if (args is not [_, var requestPath]) throw new ArgumentException("Use navigate-office ABSOLUTE_REQUEST_JSON");
            var result = NativeMediaCommand.NavigateOfficeAsync(requestPath).GetAwaiter().GetResult();
            Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            return 0;
        }
        if (args[0] == "render-presentation")
        {
            if (args is not [_, var requestPath]) throw new ArgumentException("Usage: render-presentation ABSOLUTE_REQUEST_JSON");
            var result = NativeMediaCommand.RenderPresentationRequestAsync(requestPath).GetAwaiter().GetResult();
            Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            return 0;
        }
        if (args[0] == "extract-legacy-text")
        {
            if (args is not [_, var requestPath])
                throw new ArgumentException("Usage: extract-legacy-text ABSOLUTE_REQUEST_JSON");
            var result = NativeMediaCommand.RunLegacyOfficeRequestFileAsync(requestPath).GetAwaiter().GetResult();
            // Relaxed escaping keeps CJK text as UTF-8 (3 bytes per character) instead of 6-byte escapes inside the output bound.
            var line = JsonSerializer.SerializeToUtf8Bytes(result, new JsonSerializerOptions
            { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            // Raw UTF-8 on the pipe: Console.Out would transcode to the OEM code page and turn CJK text into '?'.
            using var stdout = Console.OpenStandardOutput();
            stdout.Write(line);
            stdout.WriteByte(10);
            stdout.Flush();
            return 0;
        }
        if (args[0] == "inspect-image")
        {
            if (args is not [_, var requestPath])
                throw new ArgumentException("Usage: inspect-image ABSOLUTE_REQUEST_JSON");
            var result = NativeMediaCommand.RunImageInspectRequestFileAsync(requestPath).GetAwaiter().GetResult();
            Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            return 0;
        }
        if (args[0] == "inspect-media")
        {
            if (args is not [_, var requestPath])
                throw new ArgumentException("Usage: inspect-media ABSOLUTE_REQUEST_JSON");
            var result = NativeMediaCommand.RunInspectRequestFileAsync(requestPath).GetAwaiter().GetResult();
            Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            return 0;
        }
        if (args is not [_, var soundtrackRequestPath])
            throw new ArgumentException("Usage: extract-soundtrack ABSOLUTE_REQUEST_JSON");
        var soundtrackResult = NativeMediaCommand.RunSoundtrackRequestFileAsync(soundtrackRequestPath).GetAwaiter().GetResult();
        Console.WriteLine(JsonSerializer.Serialize(soundtrackResult, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        return 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunStdioServer(string[] args)
    {
        string? hostModelRoot = null, manifestPath = null;
        var device = "auto";
        var textOnly = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--stdio": break;
                case "--text-only": textOnly = true; break;
                case "--models" when i + 1 < args.Length: hostModelRoot = args[++i]; break;
                case "--manifest" when i + 1 < args.Length: manifestPath = args[++i]; break;
                case "--device" when i + 1 < args.Length: device = args[++i]; break;
                default: throw new ArgumentException($"Unknown or incomplete host option: {args[i]}");
            }
        }
        if (hostModelRoot is null || manifestPath is null)
            throw new ArgumentException("Usage: --stdio --models DIR --manifest FILE [--text-only] [--device auto|discrete-gpu|npu|gpu|cpu]");
        if (device is not ("auto" or "discrete-gpu" or "npu" or "gpu" or "cpu"))
            throw new ArgumentException("device must be auto, discrete-gpu, npu, gpu or cpu");
        return StdioServer.Run(hostModelRoot, manifestPath, textOnly, device);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunEmbedTokens(string textModelRoot, string fixturePath, string reportDirectory)
    {
        Console.WriteLine(JsonSerializer.Serialize(TextProbe.Run(textModelRoot, fixturePath, reportDirectory), JsonOptions));
        return 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunInspectModel(string modelRoot)
    {
        Console.WriteLine(JsonSerializer.Serialize(ModelProbe.Inspect(modelRoot), JsonOptions));
        return 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunEnvironmentCommand()
    {
        object? catalogInfo = null;
        string? registrationStatus = null;
        var registrations = new List<string>();
        try
        {
            var catalog = Microsoft.Windows.AI.MachineLearning.ExecutionProviderCatalog.GetDefault();
            if (catalog != null)
            {
                try
                {
                    var reg = catalog.RegisterCertifiedAsync().AsTask().GetAwaiter().GetResult();
                    registrationStatus = $"RegisterCertifiedAsync reported {reg.Count} provider(s): {string.Join(", ", reg.Select(p => p.Name))}";
                }
                catch (Exception ex)
                {
                    registrationStatus = $"RegisterCertifiedAsync failed: {ex.GetType().Name}: {ex.Message}";
                }

                foreach (var provider in catalog.FindAllProviders())
                {
                    if (provider.ReadyState != Microsoft.Windows.AI.MachineLearning.ExecutionProviderReadyState.Ready) continue;
                    if (string.IsNullOrWhiteSpace(provider.LibraryPath)) continue;
                    if (!ExecutionProviderManager.TryVerifyCatalogLibrarySignature(provider.LibraryPath, out var verifiedPath, out var untrustedReason, out var accessDenied))
                    {
                        registrations.Add(accessDenied
                            ? provider.Name + "=managed-by-os"
                            : provider.Name + "=untrusted-signature:" + untrustedReason);
                        continue;
                    }
                    try
                    {
                        OrtEnv.Instance().RegisterExecutionProviderLibrary(provider.Name, verifiedPath);
                        registrations.Add(provider.Name + "=" + verifiedPath);
                    }
                    catch (Exception ex) when (ex.Message.Contains("already registered", StringComparison.OrdinalIgnoreCase))
                    {
                        registrations.Add(provider.Name + "=already-registered");
                    }
                    catch (Exception ex)
                    {
                        registrations.Add(provider.Name + "=failed:" + ex.Message);
                    }
                }

                var providers = catalog.FindAllProviders().Select(p => new
                {
                    name = p.Name,
                    readyState = p.ReadyState.ToString(),
                    libraryPath = p.LibraryPath,
                    certification = p.Certification.ToString()
                }).ToArray();
                catalogInfo = new { available = true, registrationStatus, providers };
            }
            else
            {
                catalogInfo = new { available = false, reason = "GetDefault returned null" };
            }
        }
        catch (Exception ex)
        {
            catalogInfo = new { available = false, error = ex.GetType().FullName, message = ex.Message };
        }

        var environment = OrtEnv.Instance();
        var availableProviders = environment.GetAvailableProviders();
        var epDevices = environment.GetEpDevices().Select(device => new
        {
            ep = device.EpName,
            type = device.HardwareDevice.Type.ToString(),
            deviceType = device.HardwareDevice.Type.ToString(),
            device_id = device.HardwareDevice.DeviceId,
            deviceId = device.HardwareDevice.DeviceId,
            vendor_id = device.HardwareDevice.VendorId,
            vendorId = device.HardwareDevice.VendorId
        }).ToArray();
        var loaded = Process.GetCurrentProcess().Modules.Cast<ProcessModule>()
            .Where(module => string.Equals(module.ModuleName, "onnxruntime.dll", StringComparison.OrdinalIgnoreCase))
            .Select(module => module.FileName).ToArray();

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            phase = "P0",
            ok = true,
            ort_version = environment.GetVersionString(),
            ortVersion = environment.GetVersionString(),
            libraries = registrations,
            available = availableProviders,
            availableProviders,
            devices = epDevices,
            epDevices,
            loadedOrtModules = loaded,
            catalog = catalogInfo,
            provider_downloads_allowed = false,
            providerDownloadsAllowed = false,
            productionConnected = false
        }, JsonOptions));
        return 0;
    }
}
