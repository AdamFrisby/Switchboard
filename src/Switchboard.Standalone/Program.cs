using Switchboard.Standalone;
using Switchboard;
using System.Text.Json;

const string help = """
Switchboard standalone tools: local MCP diagnostics, native Copilot and an experimental Codex bridge.

  dotnet run --project src/Switchboard.Standalone -- mcp --help
  dotnet run --project src/Switchboard.Standalone -- copilot --help
  dotnet run --project src/Switchboard.Standalone -- runner --help

  dotnet run --project src/Switchboard.Standalone -- dry-run --project PROJECT --workspace ABSOLUTE_PATH --broker MCP_URL

The dry-run validates trusted launch inputs and prints the integration plan only.
It does not register a session, grant routes, contact a broker, read credentials,
start Codex, spend model quota, or modify your normal interactive CLI setup.

Run the synthetic protocol proof with:
  dotnet run --project tests/Switchboard.Standalone.Specs

See docs/copilot-native.md for native Copilot setup; docs/standalone.md covers the Codex compatibility gap.
""";
try
{
    if (args.Length == 0 || args is ["help"] or ["--help"]) { Console.WriteLine(help); return; }
    if (args[0] == "mcp") { Environment.ExitCode = await LocalMcpCommand.RunAsync(args[1..]); return; }
    if (args[0] == "copilot") { Environment.ExitCode = await NativeCopilotCommand.RunAsync(args[1..]); return; }
    if (args[0] == "runner") { Environment.ExitCode = await RunnerCommand.RunAsync(args[1..]); return; }
    if (args[0] != "dry-run") throw new ArgumentException("Expected mcp, dry-run, copilot or runner; see --help");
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
    Console.Error.WriteLine("Invalid standalone command or launch inputs. Use --help.");
    Environment.ExitCode = 2;
}
catch (BridgeException e)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { code = e.Code, message = e.Message }));
    Environment.ExitCode = 1;
}
catch (SwitchboardException e)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { code = e.Code, message = e.Message }));
    Environment.ExitCode = 1;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Native run canceled; confirm the exact session is revoked with the operator CLI.");
    Environment.ExitCode = 130;
}
catch (Exception)
{
    Console.Error.WriteLine("Standalone execution failed. Raw errors are suppressed; check protected storage and confirm the exact session's revocation.");
    Environment.ExitCode = 1;
}
