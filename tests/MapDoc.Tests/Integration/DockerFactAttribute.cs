using System.Diagnostics;

namespace MapDoc.Tests.Integration;

/// <summary>
/// Executes a test when Docker is reachable, or skips locally when Docker is not running.
/// Set <c>MAPDOC_REQUIRE_DOCKER=true</c> (used in CI) to disable skipping and fail if Docker is unavailable.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class DockerFactAttribute : FactAttribute
{
    private static readonly Lazy<bool> IsDockerAvailable = new(CheckDockerAvailable);

    public DockerFactAttribute()
    {
        var requireDocker = Environment.GetEnvironmentVariable("MAPDOC_REQUIRE_DOCKER");
        if (string.Equals(requireDocker, "true", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(requireDocker, "1", StringComparison.Ordinal))
        {
            return;
        }

        if (!IsDockerAvailable.Value)
        {
            Skip = "Docker daemon is not available. Start Docker Desktop or set MAPDOC_REQUIRE_DOCKER=true to run Testcontainers tests.";
        }
    }

    private static bool CheckDockerAvailable()
    {
        try
        {
            var psi = new ProcessStartInfo("docker", "info --format '{{.ServerVersion}}'")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return false;
            }

            if (!proc.WaitForExit(3000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
                return false;
            }

            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
