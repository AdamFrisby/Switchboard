using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Switchboard.Standalone;

/// <summary>The trusted operator entry point. It never provisions credentials or grants routes.</summary>
internal static class NativeCopilotCommand
{
    internal const string Help = """
        Native Copilot on Linux: one fresh prompt-mode session, closed after success and revoked after failure.

          switchboard-standalone copilot --database EXISTING_DB --copilot ABSOLUTE_EXECUTABLE
              --session UUID --project PROJECT --workspace ABSOLUTE_DIRECTORY --broker http://127.0.0.1:5080/mcp
              --token-env APPROVED_SESSION_CREDENTIAL --prompt "YOUR PROMPT" [--timeout-seconds 600]
              [--management-tools true]
              [--approval-request SAVED_REQUEST --approval-fingerprint SAVED_HASH]

        Register the same UUID first with harness copilot-native and the exact project and actual cwd.
        The existing credential is read from the named environment variable, never from argv.
        Management tools are opt-in and require matching existing owner-issued scopes for this session.
        The option exposes scoped inspect/approve/deny/revoke; it never creates or expands authority.
        Approval admission is opt-in and requires the saved request's current exact recipient set.
        Pending/denied admission starts no child and leaves the unadopted registration for inspection.
        Use worker-prepare/worker-status first. This command never waits for approval or retries a model.
        Only explicitly allowlisted COPILOT_PROVIDER_* values and COPILOT_MODEL are passed to the child.
        Require BASE_URL, TYPE, WIRE_API, MODEL or MODEL_ID, MAX_PROMPT_TOKENS and MAX_OUTPUT_TOKENS.
        HTTPS providers additionally require one existing API_KEY or BEARER_TOKEN. Provider usage may cost money.
        This launcher does not enforce free pricing, provision provider access, or retry a failed run.

        Use a dedicated messaging workspace without auto-loaded hooks, agents, skills, plugins or MCP config.
        Its canonical actual path is the binding; the project string is only the operator's project label.
        No resume, interactive switching, fork, remote attach, subagents or arbitrary CLI flags are supported.
        Ctrl-C/SIGTERM stops the child and revokes. SIGKILL requires finite expiry or operator revocation.
        See docs/copilot-native.md for operator acceptance and recovery steps.
        """;

    private static readonly string[] ProviderVariables =
    [
        "COPILOT_PROVIDER_BASE_URL", "COPILOT_PROVIDER_TYPE", "COPILOT_PROVIDER_WIRE_API",
        "COPILOT_PROVIDER_API_KEY", "COPILOT_PROVIDER_BEARER_TOKEN", "COPILOT_MODEL",
        "COPILOT_PROVIDER_MODEL_ID", "COPILOT_PROVIDER_WIRE_MODEL", "COPILOT_PROVIDER_MAX_PROMPT_TOKENS",
        "COPILOT_PROVIDER_MAX_OUTPUT_TOKENS", "COPILOT_PROVIDER_AZURE_API_VERSION"
    ];

    internal static Dictionary<string, string> Parse(string[] args)
    {
        string[] required = ["database", "copilot", "session", "project", "workspace", "broker", "token-env", "prompt"];
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i += 2)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length)
                throw new ArgumentException("Use --name value pairs; see copilot --help");
            var name = args[i][2..];
            if ((!required.Contains(name) && name is not ("timeout-seconds" or "management-tools" or "approval-request" or "approval-fingerprint")) || !result.TryAdd(name, args[i + 1]))
                throw new ArgumentException("Unknown or repeated option; see copilot --help");
        }
        foreach (var name in required)
            if (!result.TryGetValue(name, out var value) || string.IsNullOrWhiteSpace(value))
                throw new ArgumentException($"Missing --{name}; see copilot --help");
        if (!ValidEnvironmentName(result["token-env"])) throw new ArgumentException("--token-env must name an environment variable, not contain a credential");
        if (result.TryGetValue("management-tools", out var management) && management is not ("true" or "false"))
            throw new ArgumentException("--management-tools must be true or false");
        if (result.ContainsKey("approval-request") != result.ContainsKey("approval-fingerprint"))
            throw new ArgumentException("Provide both --approval-request and --approval-fingerprint from the saved preparation receipt");
        if (result.TryGetValue("timeout-seconds", out var timeout) &&
            (!int.TryParse(timeout, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds is < 1 or > 3600))
            throw new ArgumentException("--timeout-seconds must be 1..3600");
        return result;
    }

    private static bool ValidEnvironmentName(string value) => value.Length is > 0 and <= 128 &&
        (char.IsAsciiLetter(value[0]) || value[0] == '_') && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    internal static void ValidateProviderVariableNames(IEnumerable<string> names)
    {
        if (names.Any(name => name.StartsWith("COPILOT_PROVIDER_", StringComparison.Ordinal) && !ProviderVariables.Contains(name)))
            throw new BridgeException("unsupported_provider_configuration",
                "An unsupported COPILOT_PROVIDER_* variable is set. Use only the documented explicit values in this launch environment; key commands, custom headers and transport overrides are unsupported. Your saved configuration was not changed.");
    }

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is ["--help"] or ["help"]) { Console.WriteLine(Help); return 0; }
        var values = Parse(args);
        var database = Path.GetFullPath(values["database"]);
        if (!File.Exists(database)) throw new BridgeException("database_missing", "Initialize the intended database first; no file was created");
        var launch = new TrustedLaunch(values["project"], values["workspace"]);
        if (Path.GetRelativePath(launch.Workspace, database) is var relative && !Path.IsPathRooted(relative) &&
            relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new BridgeException("unsafe_database_location", "Keep the operator database outside the agent workspace");
        ValidateProviderVariableNames(Environment.GetEnvironmentVariables().Keys.Cast<string>());
        var credential = Environment.GetEnvironmentVariable(values["token-env"])
            ?? throw new BridgeException("credential_unavailable", "The named variable must hold the existing approved session credential");
        var provider = ProviderVariables.Select(name => (name, value: Environment.GetEnvironmentVariable(name)))
            .Where(p => p.value is not null).ToDictionary(p => p.name, p => p.value!, StringComparer.Ordinal);
        var timeout = values.TryGetValue("timeout-seconds", out var text)
            ? TimeSpan.FromSeconds(int.Parse(text, CultureInfo.InvariantCulture)) : TimeSpan.FromMinutes(10);
        var options = new NativeCopilotOptions(values["copilot"], launch, values["session"], credential,
            new Uri(values["broker"], UriKind.Absolute), values["prompt"], provider, runTimeout: timeout,
            enableManagementTools: values.GetValueOrDefault("management-tools") == "true",
            approvalRequirement: values.TryGetValue("approval-request", out var request)
                ? new(request, values["approval-fingerprint"]) : null);
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler interrupt = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += interrupt;
        using var terminate = OperatingSystem.IsLinux() ? PosixSignalRegistration.Create(PosixSignal.SIGTERM,
            context => { context.Cancel = true; stop.Cancel(); }) : null;
        try
        {
            await using var launcher = NativeCopilotLauncher.AdoptApprovedSession(new QueueStore(database), options);
            var result = await launcher.RunAsync(Console.Out, Console.Error, stop.Token);
            Console.Error.WriteLine(JsonSerializer.Serialize(new { session = result.SessionId,
                revoked = result.RevocationConfirmed, closed = result.ClosureConfirmed, sameInstanceConfirmed = result.SameInstanceConfirmed, nativeExitCode = result.ExitCode }));
            return result.ExitCode;
        }
        finally { Console.CancelKeyPress -= interrupt; }
    }
}
