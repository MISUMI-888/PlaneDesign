using System.Text;
using PlaneDesign.Mcp.Protocol;
using PlaneDesign.Mcp.Tools;

namespace PlaneDesign.Mcp;

public static class Program
{
    private const string AllowedRootEnvVar = "PLANEDESIGN_ALLOWED_ROOT";

    public static async Task<int> Main(string[] args)
    {
        ConfigureStdioEncoding();

        if (!TryResolveAllowedRoot(
                args,
                Environment.GetEnvironmentVariable,
                Directory.GetCurrentDirectory,
                out var allowedRoot,
                out var parseError))
        {
            await Console.Error.WriteLineAsync($"PlaneDesign.Mcp argument error: {parseError}").ConfigureAwait(false);
            return 1;
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cts.Cancel();
        };

        try
        {
            await Console.Error.WriteLineAsync($"PlaneDesign.Mcp starting (allowedRoot={allowedRoot})").ConfigureAwait(false);

            var registry = new McpToolRegistry(allowedRoot);
            var server = new McpStdioServer(registry);
            await server.RunAsync(Console.In, Console.Out, cts.Token).ConfigureAwait(false);

            await Console.Error.WriteLineAsync("PlaneDesign.Mcp stopped.").ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            await Console.Error.WriteLineAsync("PlaneDesign.Mcp stopped.").ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync($"PlaneDesign.Mcp fatal error: {ex}").ConfigureAwait(false);
            return 1;
        }
    }

    internal static bool TryResolveAllowedRoot(
        string[] args,
        Func<string, string?> getEnvironmentVariable,
        Func<string> getCurrentDirectory,
        out string allowedRoot,
        out string? errorMessage)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        ArgumentNullException.ThrowIfNull(getCurrentDirectory);

        string? cliAllowedRoot = null;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            if (string.Equals(arg, "--allowed-root", StringComparison.Ordinal))
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    allowedRoot = string.Empty;
                    errorMessage = "Option '--allowed-root' requires a non-empty directory argument.";
                    return false;
                }

                cliAllowedRoot = args[++i];
                continue;
            }

            if (arg.StartsWith("--allowed-root=", StringComparison.Ordinal))
            {
                var value = arg["--allowed-root=".Length..];
                if (string.IsNullOrWhiteSpace(value))
                {
                    allowedRoot = string.Empty;
                    errorMessage = "Option '--allowed-root=' requires a non-empty directory argument.";
                    return false;
                }

                cliAllowedRoot = value;
                continue;
            }

            allowedRoot = string.Empty;
            errorMessage = $"Unknown argument '{arg}'. Supported options: --allowed-root <dir>, --allowed-root=<dir>.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(cliAllowedRoot))
        {
            allowedRoot = cliAllowedRoot;
            errorMessage = null;
            return true;
        }

        var envAllowedRoot = getEnvironmentVariable(AllowedRootEnvVar);
        if (!string.IsNullOrWhiteSpace(envAllowedRoot))
        {
            allowedRoot = envAllowedRoot;
            errorMessage = null;
            return true;
        }

        allowedRoot = getCurrentDirectory();
        errorMessage = null;
        return true;
    }

    private static void ConfigureStdioEncoding()
    {
        try
        {
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            Console.InputEncoding = utf8NoBom;
            Console.OutputEncoding = utf8NoBom;
        }
        catch (IOException)
        {
            // Redirected/headless hosts may not support changing console encoding; proceed with host streams.
        }
    }
}
