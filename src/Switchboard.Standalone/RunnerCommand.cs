using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Switchboard.Standalone;

internal static class RunnerCommand
{
    internal const string Help = """
        Trusted Linux runner: persistent nonsecret setup, immutable preparation and one fresh invocation.

          runner configure --state NEW_PRIVATE_DIRECTORY --database EXISTING_DB --broker http://127.0.0.1:5080/mcp
              --copilot ABSOLUTE_APPROVED_EXECUTABLE --profile EXISTING_PROFILE [--timeout-seconds 600] [--management-tools false]
          runner prepare --state DIRECTORY --request REQUEST_ID --session FRESH_UUID --recipients SESSION[,SESSION]
              --session-expires-at FIXED_ISO8601 --expires-at FIXED_ISO8601 --token-env APPROVED_CREDENTIAL_VARIABLE
          runner status --state DIRECTORY --request REQUEST_ID
          runner launch --state DIRECTORY --request REQUEST_ID --token-env APPROVED_CREDENTIAL_VARIABLE --prompt-file FILE

        The configured profile must be enabled, use copilot-native and bind the actual clean workspace.
        Profile/ceiling/delegation changes and the manager approval are explicit existing operator/MCP steps.
        Prepare registers only from that trusted profile using an existing approved credential; it grants no route.
        Retry prepare with exactly the same session, recipients and absolute deadlines to reconcile its saved intent.
        Status reconciles a committed preparation after an interrupted receipt write, without issuing credentials.
        Pending readiness starts nothing. Launch uses the saved exact approval and existing native isolation/cleanup.
        Any prior launch admission, including an unknown result, blocks another invocation. Never delete/reset it to retry.
        State/receipts must stay private, stable and outside worker workspaces. No credentials, provider values or prompt
        are saved. Supply approved provider configuration at launch as documented in copilot --help.
        Only Linux fresh prompt mode is supported; no daemon, model retry, automatic grants or interactive session switching.
        Retention is bounded: 4096 request receipts per runner, 4096 broker requests retained seven days, 10000 bindings,
        100000 messages. See docs/runner.md for the supported pilot envelope and recovery.
        """;

    internal static async Task<int> RunAsync(string[] args, TextWriter? output = null)
    {
        output ??= Console.Out;
        if (args is ["--help"] or ["help"]) { output.WriteLine(Help); return 0; }
        if (!OperatingSystem.IsLinux()) throw new BridgeException("runner_platform", "The trusted runner currently supports Linux only");
        if (args.Length == 0) throw new ArgumentException("Choose configure, prepare, status or launch; see runner --help");
        var options = Parse(args);
        var statePath = options["state"];
        if (args[0] == "configure")
        {
            var timeout = options.TryGetValue("timeout-seconds", out var raw) ? int.Parse(raw, NumberStyles.None, CultureInfo.InvariantCulture) : 600;
            if (options.TryGetValue("management-tools", out var management) && management is not ("true" or "false")) throw new ArgumentException("Use true or false for management tools");
            var configured = RunnerState.Configure(statePath, options["database"], options["broker"], options["copilot"], options["profile"],
                timeout, options.GetValueOrDefault("management-tools") == "true");
            output.WriteLine(JsonSerializer.Serialize(new { configured = true, configurationSha256 = configured.ConfigurationSha256,
                configuration = configured.Configuration, capacityWarnings = RunnerState.CapacityWarnings }, RunnerState.Json));
            return 0;
        }
        var state = RunnerState.Open(statePath);
        var request = options["request"];
        if (args[0] == "status") { output.WriteLine(JsonSerializer.Serialize(state.Status(request), RunnerState.Json)); return 0; }
        RunnerState.ValidateEnvironmentName(options["token-env"]);
        if (args[0] == "prepare")
        {
            var token = Environment.GetEnvironmentVariable(options["token-env"]) ?? throw new BridgeException("credential_unavailable", "Supply the existing session credential in the named variable");
            var result = state.Prepare(request, options["session"], options["recipients"].Split(','),
                Absolute(options["session-expires-at"]), Absolute(options["expires-at"]), token);
            output.WriteLine(JsonSerializer.Serialize(new { request = result, next = "runner status, then explicit manager approval before runner launch",
                capacityWarnings = RunnerState.CapacityWarnings }, RunnerState.Json)); return 0;
        }
        var file = new FileInfo(options["prompt-file"]);
        if (!file.Exists || file.Length is < 1 or > 131072 || (file.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new BridgeException("runner_prompt", "Require an existing bounded prompt file, not a symbolic link");
        string prompt;
        using (var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (stream.Length > 131072) throw new BridgeException("runner_prompt", "Prompt file is too large");
            var bytes = new byte[checked((int)stream.Length)]; stream.ReadExactly(bytes);
            try { prompt = new UTF8Encoding(false, true).GetString(bytes); }
            catch (DecoderFallbackException) { throw new BridgeException("runner_prompt", "Prompt file must be valid UTF-8"); }
        }
        return await state.LaunchAsync(request, options["token-env"], prompt);
    }

    private static Dictionary<string, string> Parse(string[] args)
    {
        string[] required = args[0] switch
        {
            "configure" => ["state", "database", "broker", "copilot", "profile"],
            "prepare" => ["state", "request", "session", "recipients", "session-expires-at", "expires-at", "token-env"],
            "status" => ["state", "request"],
            "launch" => ["state", "request", "token-env", "prompt-file"],
            _ => throw new ArgumentException("Unknown runner command; see runner --help")
        };
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i += 2)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length) throw new ArgumentException("Use --name value pairs");
            var key = args[i][2..];
            if ((!required.Contains(key) && !(args[0] == "configure" && key is "timeout-seconds" or "management-tools")) ||
                string.IsNullOrWhiteSpace(args[i + 1]) || !result.TryAdd(key, args[i + 1])) throw new ArgumentException("Unknown, empty or repeated runner option");
        }
        if (required.Any(x => !result.ContainsKey(x))) throw new ArgumentException("Missing runner option; see --help");
        return result;
    }
    private static long Absolute(string value)
    {
        var offset = value.EndsWith('Z') || (value.Length >= 6 && value[^6] is '+' or '-' && value[^3] == ':');
        if (!offset || !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var result))
            throw new ArgumentException("Require a fixed ISO8601 expiry with explicit offset");
        return result.ToUnixTimeSeconds();
    }
}
