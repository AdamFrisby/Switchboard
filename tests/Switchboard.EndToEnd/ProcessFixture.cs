using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Switchboard.EndToEnd;

internal sealed class ProcessFixture : IAsyncDisposable
{
    private readonly string dotnet;
    private readonly CancellationToken cancellation;
    private readonly List<OwnedProcess> children = [];
    private readonly string binaries;
    private readonly string database;
    private OwnedProcess? broker;
    public string Root { get; }
    public Uri Address { get; private set; } = null!;

    public ProcessFixture(string dotnet, CancellationToken cancellation)
    {
        this.dotnet = dotnet; this.cancellation = cancellation;
        Root = Path.Combine(Path.GetTempPath(), "switchboard-e2e-" + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(Root);
        else Directory.CreateDirectory(Root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        binaries = Path.Combine(Root, "frozen-binaries");
        // Never rebuild/change the server halfway through a recovery scenario.
        CopyDirectory(AppContext.BaseDirectory, binaries);
        database = Path.Combine(Root, "operator", "broker.db");
        Directory.CreateDirectory(Path.Combine(Root, "ledgers"));
        if (!File.Exists(Path.Combine(binaries, "Switchboard.runtimeconfig.json")))
            throw new JourneyFailure("Build output must include the broker runtime configuration");
    }
    public SessionIdentity Session(string id, string project, string workspace)
    {
        var path = Path.Combine(Root, "workspaces", workspace); Directory.CreateDirectory(path);
        return new(id, project, path);
    }
    public async Task<JsonElement> Admin(params string[] arguments) => await AdminWithToken(null, arguments);
    public async Task Register(SessionIdentity session)
    {
        await AdminWithToken(session.Token, ["register", "--id", session.Id, "--harness", SessionIdentity.Harness,
            "--project", session.Project, "--workspace", session.Workspace, "--token-env", "SWITCHBOARD_E2E_TOKEN", "--ttl-minutes", "10"]);
    }
    private async Task<JsonElement> AdminWithToken(string? token, string[] arguments)
    {
        var process = Start("Switchboard.dll", ["admin", database, .. arguments], Root,
            token is null ? [] : new() { ["SWITCHBOARD_E2E_TOKEN"] = token });
        var output = process.Process.StandardOutput.ReadToEndAsync(cancellation);
        await process.Process.WaitForExitAsync(cancellation).WaitAsync(TimeSpan.FromSeconds(20), cancellation);
        var text = await output;
        if (process.Process.ExitCode != 0) throw new JourneyFailure($"Operator {arguments[0]} failed (exit {process.Process.ExitCode}); output withheld to keep credentials private");
        if (text.Length > 65536) throw new JourneyFailure("Operator output exceeded the harness bound");
        using var json = JsonDocument.Parse(text); return json.RootElement.Clone();
    }
    public async Task StartBroker()
    {
        if (broker is not null) throw new JourneyFailure("The previous owned broker must be stopped first");
        broker = Start("Switchboard.dll", ["serve"], Root, new()
        {
            ["Switchboard__Database"] = database, ["Switchboard__EventsEnabled"] = "false",
            ["ASPNETCORE_URLS"] = "http://127.0.0.1:0", ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["Logging__LogLevel__Default"] = "Warning", ["Logging__LogLevel__Microsoft.Hosting.Lifetime"] = "Information"
        });
        var running = broker;
        var ready = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        broker.OutputDrain = Task.Run(async () =>
        {
            while (await running.Process.StandardOutput.ReadLineAsync() is { } line)
            {
                const string marker = "Now listening on: "; var start = line.IndexOf(marker, StringComparison.Ordinal);
                if (start >= 0 && Uri.TryCreate(line[(start + marker.Length)..].Trim(), UriKind.Absolute, out var uri)
                    && uri.Scheme == "http" && uri.Host == "127.0.0.1" && uri.Port > 0) ready.TrySetResult(uri);
            }
            ready.TrySetException(new JourneyFailure("Owned broker exited before reporting loopback readiness"));
        });
        Address = await ready.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellation);
        using var http = Http();
        using var response = await http.GetAsync(new Uri(Address, "/health"), cancellation);
        using var health = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellation));
        if (!response.IsSuccessStatusCode || !health.RootElement.GetProperty("configured").GetBoolean()
            || health.RootElement.GetProperty("eventsEnabled").GetBoolean())
            throw new JourneyFailure("Loopback broker health/configuration check failed");
    }
    public async Task CrashBroker()
    {
        var current = broker ?? throw new JourneyFailure("No owned broker to terminate");
        await current.Kill(); broker = null;
    }
    public async Task<ClientProcess> Connect(SessionIdentity session)
    {
        var process = Start("Switchboard.EndToEnd.dll", ["--client"], session.Workspace, new()
        {
            ["SWITCHBOARD_E2E_TOKEN"] = session.Token,
            ["SWITCHBOARD_E2E_ENDPOINT"] = new Uri(Address, "/mcp").AbsoluteUri,
            ["SWITCHBOARD_E2E_LEDGER"] = Path.Combine(Root, "ledgers", session.Id + ".db")
        });
        var client = new ClientProcess(process, cancellation);
        var hello = await client.Read();
        if (!hello.TryGetProperty("ready", out var ready) || !ready.GetBoolean()) throw new JourneyFailure("Synthetic SDK client initialization failed");
        client.Tools = hello.GetProperty("tools").EnumerateArray().Select(x => x.GetString()!).ToArray();
        return client;
    }
    public async Task<HttpStatusCode> Probe(string path, string? token = null, bool origin = false)
    {
        using var http = Http(); using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Address, path));
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (origin) request.Headers.Add("Origin", "https://synthetic.invalid");
        using var response = await http.SendAsync(request, cancellation); return response.StatusCode;
    }
    private static HttpClient Http() => new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(10) };
    private OwnedProcess Start(string assembly, string[] args, string cwd, Dictionary<string, string> environment)
    {
        cancellation.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(dotnet)
        {
            WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        info.ArgumentList.Add(Path.Combine(binaries, assembly)); foreach (var arg in args) info.ArgumentList.Add(arg);
        // Do not inherit host Switchboard configuration, proxy settings, or real credentials.
        info.Environment.Clear();
        foreach (var name in new[] { "PATH", "DOTNET_ROOT", "DOTNET_ROOT_X64", "SystemRoot", "WINDIR", "TEMP", "TMP", "TMPDIR" })
            if (Environment.GetEnvironmentVariable(name) is { } value) info.Environment[name] = value;
        info.Environment["DOTNET_PROCESSOR_COUNT"] = "2"; info.Environment["DOTNET_GCHeapHardLimit"] = "0x40000000";
        info.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"; info.Environment["DOTNET_NOLOGO"] = "1";
        foreach (var pair in environment) info.Environment[pair.Key] = pair.Value;
        var process = Process.Start(info) ?? throw new JourneyFailure("Could not start an owned .NET child");
        var owned = new OwnedProcess(process); children.Add(owned); return owned;
    }
    public async ValueTask DisposeAsync()
    {
        var failures = 0;
        // One bad process/drain must not prevent attempts to close the remaining owned children.
        foreach (var process in children.AsEnumerable().Reverse())
            try { await process.DisposeAsync(); } catch { failures++; }
        // This freshly allocated fixture is the only directory the harness removes.
        try { Directory.Delete(Root, recursive: true); } catch { failures++; }
        if (failures > 0) throw new JourneyFailure($"Owned fixture cleanup incomplete ({failures} operations); no success is claimed");
    }
    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source)) File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        foreach (var directory in Directory.EnumerateDirectories(source)) CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
    }
}

internal sealed class SessionIdentity(string id, string project, string workspace)
{
    public const string Harness = "synthetic-mcp-client";
    public string Id { get; } = id;
    public string Project { get; } = project;
    public string Workspace { get; } = workspace;
    public string Token { get; } = "synthetic-only-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
}

internal sealed class OwnedProcess : IAsyncDisposable
{
    public Process Process { get; }
    public Task? OutputDrain { get; set; }
    private readonly Task errors;
    public OwnedProcess(Process process)
    {
        Process = process;
        errors = Task.Run(async () => { while (await process.StandardError.ReadLineAsync() is not null) { } });
    }
    public async Task Kill()
    {
        if (!Process.HasExited) Process.Kill(entireProcessTree: true); // Only a handle created and retained by this harness.
        await Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        if (OutputDrain is not null) await OutputDrain.WaitAsync(TimeSpan.FromSeconds(10));
        await errors.WaitAsync(TimeSpan.FromSeconds(10));
    }
    public async ValueTask DisposeAsync() { try { await Kill(); } finally { Process.Dispose(); } }
}

internal sealed class ClientProcess(OwnedProcess child, CancellationToken cancellation)
{
    public string[] Tools { get; set; } = [];
    public Task Crash() => child.Kill();
    public async Task<JsonElement> Read()
    {
        var line = await child.Process.StandardOutput.ReadLineAsync(cancellation).AsTask().WaitAsync(TimeSpan.FromSeconds(25), cancellation);
        if (line is null) throw new JourneyFailure("Owned synthetic SDK client exited unexpectedly");
        if (line.Length > 131072) throw new JourneyFailure("Synthetic client response exceeded the harness bound");
        using var json = JsonDocument.Parse(line); return json.RootElement.Clone();
    }
    public async Task<JsonElement> Command(object request)
    {
        await child.Process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request).AsMemory(), cancellation);
        await child.Process.StandardInput.FlushAsync(cancellation);
        var reply = await Read();
        if (reply.TryGetProperty("clientError", out var error)) throw new JourneyFailure($"Synthetic SDK client operation failed ({error.GetString()}); diagnostic text withheld");
        return reply;
    }
    public async Task<JsonElement> Tool(string name, object? arguments = null, string? expectedError = null)
    {
        var response = await Command(new { operation = "tool", name = "switchboard_" + name, arguments = arguments ?? new { } });
        var payload = response.GetProperty("payload"); var failed = response.GetProperty("isError").GetBoolean();
        if (expectedError is null && failed) throw new JourneyFailure($"{name} unexpectedly failed: {payload.GetProperty("code").GetString()}");
        if (expectedError is not null && (!failed || payload.GetProperty("code").GetString() != expectedError))
            throw new JourneyFailure($"{name} did not return expected {expectedError}");
        return payload.Clone();
    }
}
internal sealed class JourneyFailure(string message) : Exception(message);
