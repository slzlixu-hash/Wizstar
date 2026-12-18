using System.Diagnostics;
using System.Text;

namespace Wizstar.E2E.Harness;

public sealed record NodeTestRunResult(
    int ExitCode,
    string StdOut,
    string StdErr,
    TimeSpan Elapsed);

public static class NodeTestBridge
{
    public static Task<NodeTestRunResult> RunAsync(
        string nodeDirectory,
        IEnumerable<string> testFilePatterns,
        E2ETestConfig? config = null,
        IReadOnlyDictionary<string, string?>? extraEnv = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default) =>
        RunAsync(nodeDirectory, testFilePatterns, config, extraEnv, timeout, testNamePattern: null, ct);

    public static async Task<NodeTestRunResult> RunAsync(
        string nodeDirectory,
        IEnumerable<string> testFilePatterns,
        E2ETestConfig? config,
        IReadOnlyDictionary<string, string?>? extraEnv,
        TimeSpan? timeout,
        string? testNamePattern,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeDirectory);
        var patterns = testFilePatterns.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (patterns.Count == 0)
        {
            throw new ArgumentException("At least one test file pattern is required.", nameof(testFilePatterns));
        }

        var psi = new ProcessStartInfo
        {
            FileName = "node",
            WorkingDirectory = nodeDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        psi.ArgumentList.Add("--test");
        if (!string.IsNullOrWhiteSpace(testNamePattern))
        {
            psi.ArgumentList.Add("--test-name-pattern");
            psi.ArgumentList.Add(testNamePattern);
        }
        foreach (var pattern in patterns)
        {
            psi.ArgumentList.Add(pattern);
        }

        if (config is not null)
        {
            psi.Environment["WIZSTAR_E2E_MODE"] = config.Mode;
            psi.Environment["WIZSTAR_API_URL"] = config.WizstarApiUrl;
            psi.Environment["WIZSTAR_API_BASE"] = config.WizstarApiUrl;
            psi.Environment["WIZSTAR_API_USER"] = config.ApiUser;
            psi.Environment["WIZSTAR_API_PASSWORD"] = config.ApiPassword;
            psi.Environment["MCP_COMPASS_URL"] = config.McpCompassUrl;
            psi.Environment["MCP_1688_URL"] = config.Mcp1688Url;
            psi.Environment["MCP_WXSHOP_URL"] = config.McpWxShopUrl;
            if (!string.IsNullOrWhiteSpace(config.ApiToken))
            {
                psi.Environment["WIZSTAR_API_TOKEN"] = config.ApiToken;
            }
        }

        if (extraEnv is not null)
        {
            foreach (var (k, v) in extraEnv)
            {
                if (v is null)
                {
                    psi.Environment.Remove(k);
                }
                else
                {
                    psi.Environment[k] = v;
                }
            }
        }

        var sw = Stopwatch.StartNew();
        using var proc = new Process { StartInfo = psi };
        proc.Start();

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout ?? TimeSpan.FromSeconds(60));

        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                proc.Kill(entireProcessTree: true);
            }
            catch
            {
                // best effort
            }
            throw;
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        sw.Stop();

        return new NodeTestRunResult(proc.ExitCode, stdout, stderr, sw.Elapsed);
    }
}
