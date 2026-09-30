using Switchboard.Standalone;

const string help = """
Switchboard standalone bridge: experimental protocol component, not a replacement Codex UI.

  dotnet run --project src/Switchboard.Standalone -- dry-run --project PROJECT --workspace ABSOLUTE_PATH --broker MCP_URL

The dry-run validates trusted launch inputs and prints the integration plan only.
It does not register a session, grant routes, contact a broker, read credentials,
start Codex, spend model quota, or modify your normal interactive CLI setup.

Run the synthetic protocol proof with:
  dotnet run --project tests/Switchboard.Standalone.Specs

See docs/standalone.md for the native-CLI compatibility gap and optional live-pilot decision.
""";
try
{
    if (args.Length == 0 || args is ["help"] or ["--help"]) { Console.WriteLine(help); return; }
    if (args[0] != "dry-run") throw new ArgumentException("Only dry-run is implemented; no live launcher is enabled");
    var options = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var i = 1; i < args.Length; i += 2)
    {
        if (i + 1 >= args.Length || args[i] is not ("--project" or "--workspace" or "--broker") || !options.TryAdd(args[i], args[i + 1]))
            throw new ArgumentException("Expected one each of --project, --workspace and --broker");
    }
    if (options.Count != 3) throw new ArgumentException("Require --project, --workspace and --broker");
    var launch = new TrustedLaunch(options["--project"], options["--workspace"]);
    var endpoint = new Uri(options["--broker"], UriKind.Absolute);
    BrokerToolClient.ValidateEndpoint(endpoint);
    Console.WriteLine($"Dry-run only\nProject: {launch.Project}\nWorkspace: {launch.Workspace}\nBroker: {endpoint}");
    Console.WriteLine("Plan: operator registration → fetch allowlisted MCP2 catalog → experimental dynamicTools → bind host thread.id + fresh runtime generation → exact-thread callbacks");
    Console.WriteLine("Routes start denied. A separate approved host integration must own transport, approvals and shutdown. No live session was created.");
}
catch (Exception e) when (e is ArgumentException or UriFormatException)
{
    Console.Error.WriteLine("Invalid standalone command or launch inputs. Use --help. No live action taken.");
    Environment.ExitCode = 2;
}
