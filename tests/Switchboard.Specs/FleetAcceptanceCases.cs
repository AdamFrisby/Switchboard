using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Switchboard;

/// <summary>Seventy synthetic exact sessions, fifteen trusted projects and actual stateless MCP. No model or callback.</summary>
internal static class FleetAcceptanceCases
{
    internal static async Task RunAsync(Action<bool, string> check, string root)
    {
        const int workers = 70, projects = 15;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var database = Path.Combine(root, "fleet-acceptance.db");
        WebApplication? app = null; Uri? endpoint = null;
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(20) };
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token; long rpcId = 0;
        string Id(int worker) => "fleet-worker-" + worker.ToString("D2");
        string Credential(string session) => "synthetic-fleet-credential-000000-" + session;
        string Body(int worker) => "synthetic note from " + Id(worker) + " in project-" + worker % projects;
        int[] Group(int project) => Enumerable.Range(0, workers).Where(worker => worker % projects == project).ToArray();
        int Next(int worker) { var group = Group(worker % projects); return group[(Array.IndexOf(group, worker) + 1) % group.Length]; }
        async Task StartAsync()
        {
            app = SwitchboardApp.Build([], new() { ["Switchboard:Database"] = database, ["Switchboard:EventsEnabled"] = "false", ["Logging:LogLevel:Default"] = "Warning" });
            app.Urls.Add("http://127.0.0.1:0"); await app.StartAsync(token);
            endpoint = new(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single() + "/mcp");
        }
        async Task<(bool Error, JsonElement Value)> Call(string session, string name, object arguments)
        {
            var id = Interlocked.Increment(ref rpcId);
            var metadata = new Dictionary<string, object>
            {
                ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                ["io.modelcontextprotocol/clientInfo"] = new { name = "synthetic-fleet-spec", version = "1" },
                ["io.modelcontextprotocol/clientCapabilities"] = new { }
            };
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            { Content = JsonContent.Create(new { jsonrpc = "2.0", id, method = "tools/call", @params = new { name, arguments, _meta = metadata } }) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Credential(session));
            request.Headers.Accept.ParseAdd("application/json"); request.Headers.Accept.ParseAdd("text/event-stream");
            request.Headers.Add("MCP-Protocol-Version", "2026-07-28"); request.Headers.Add("Mcp-Method", "tools/call"); request.Headers.Add("Mcp-Name", name);
            using var response = await http.SendAsync(request, token);
            if (!response.IsSuccessStatusCode) throw new Exception("Synthetic fleet HTTP status " + (int)response.StatusCode);
            var body = await response.Content.ReadAsStringAsync(token);
            if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
                body = body.Split('\n').Single(line => line.StartsWith("data:", StringComparison.Ordinal))[5..].Trim();
            using var parsed = JsonDocument.Parse(body); var rpc = parsed.RootElement;
            if (rpc.GetProperty("id").GetInt64() != id || !rpc.TryGetProperty("result", out var result)) throw new Exception("Synthetic fleet RPC correlation failed");
            using var content = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
            return (result.TryGetProperty("isError", out var error) && error.GetBoolean(), content.RootElement.Clone());
        }
        void Check(bool value, string text) => check(value, "70-session fleet: " + text);
        try
        {
            await StartAsync(); var queue = app!.Services.GetRequiredService<QueueStore>();
            var expiry = DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds();
            for (var project = 0; project < projects; project++)
                queue.PutWorkerProfile(new("profile-" + project, "synthetic-harness-" + project % 3, "project-" + project, "/synthetic/project-" + project, 600), queue.PolicyStatus().Revision);
            for (var worker = 0; worker < workers; worker++)
            {
                var project = worker % projects;
                queue.RegisterSession(new(Id(worker), "synthetic-harness-" + project % 3, "project-" + project, "/synthetic/project-" + project,
                    QueueStore.HashToken(Credential(Id(worker))), expiry));
                queue.BindWorkerSession(Id(worker), "profile-" + project, queue.PolicyStatus().Revision);
            }
            queue.RegisterSession(new("fleet-manager", "synthetic-manager", "control", "/synthetic/manager", QueueStore.HashToken(Credential("fleet-manager")), expiry));
            for (var project = 0; project < projects; project++) queue.SetProfileCeiling("profile-" + project, "profile-" + project, true, queue.PolicyStatus().Revision);
            for (var project = 0; project < projects; project++)
                queue.CreateManagerScope(new("scope-" + project, "fleet-manager", "owner-pinned-synthetic-principal", "profile-" + project, ["profile-" + project],
                    DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds(), 600), queue.PolicyStatus().Revision);
            var revision = queue.PolicyStatus().Revision;
            for (var worker = 0; worker < workers; worker++)
                queue.RequestConnections(new("request-" + worker, Id(worker), [Id(Next(worker))], DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(), revision));
            Check(queue.ListSessions().Count == 71 && queue.ListRoutes().Count == 0 && queue.PolicyStatus().Profiles.Count == projects,
                "trusted registration and pending requests create distinct identities without routes");
            var ordinary = await Call(Id(0), "switchboard_management_scopes", new { });
            var deniedManagement = await Call(Id(0), "switchboard_approval_requests", new { scope_id = "scope-0" });
            Check(!ordinary.Error && ordinary.Value.GetArrayLength() == 0 && deniedManagement.Error,
                "ordinary workers cannot borrow their project's manager authority");
            var reviewed = 0;
            for (var project = 0; project < projects; project++)
            {
                var listed = await Call("fleet-manager", "switchboard_approval_requests", new { scope_id = "scope-" + project, limit = 20 });
                if (listed.Error || listed.Value.GetArrayLength() != Group(project).Length) throw new Exception("Wrong synthetic manager page");
                foreach (var request in listed.Value.EnumerateArray())
                {
                    if (request.GetProperty("sender").GetProperty("project").GetString() != "project-" + project ||
                        request.GetProperty("recipients").EnumerateArray().Any(recipient => recipient.GetProperty("project").GetString() != "project-" + project))
                        throw new Exception("Synthetic cross-project approval disclosure");
                    var decision = await Call("fleet-manager", "switchboard_decide_connection", new
                    {
                        scope_id = "scope-" + project, request_id = request.GetProperty("id").GetString(),
                        fingerprint = request.GetProperty("fingerprint").GetString(), policy_revision = request.GetProperty("policyRevision").GetInt64(), approve = true
                    });
                    if (decision.Error || decision.Value.GetProperty("state").GetString() != "approved") throw new Exception("Synthetic approval failed");
                    reviewed++;
                }
            }
            Check(reviewed == workers && queue.ListRoutes().Count == workers, "15 scoped MCP pages approve exactly 70 reviewed one-way session relationships");
            var crossing = await Call(Id(0), "switchboard_send", new { recipient = Id(3), dedupe_key = "cross-project", body = "denied" });
            Check(crossing.Error && crossing.Value.GetProperty("code").GetString() == "route_denied", "same harness in another project does not inherit routing");
            var receipts = new string[workers];
            await Parallel.ForEachAsync(Enumerable.Range(0, workers), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = token }, async (worker, _) =>
            {
                var info = await Call(Id(worker), "switchboard_session_info", new { });
                if (info.Error || info.Value.GetProperty("session").GetProperty("id").GetString() != Id(worker) ||
                    info.Value.GetProperty("session").GetProperty("workspace").GetString() != "/synthetic/project-" + worker % projects)
                    throw new Exception("Synthetic request-context identity mismatch");
                var sent = await Call(Id(worker), "switchboard_send", new { recipient = Id(Next(worker)), dedupe_key = "note", body = Body(worker) });
                if (sent.Error) throw new Exception("Synthetic fleet send failed"); receipts[worker] = sent.Value.GetProperty("messageId").GetString()!;
            });
            Check(receipts.Distinct(StringComparer.Ordinal).Count() == workers, "bounded parallel MCP sends retain seventy exact session identities and unique receipts");
            await Parallel.ForEachAsync(Enumerable.Range(0, workers), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = token }, async (worker, _) =>
            {
                var inbox = await Call(Id(worker), "switchboard_read_inbox", new { limit = 10 });
                if (inbox.Error || inbox.Value.GetArrayLength() != 1) throw new Exception("Synthetic inbox isolation failed");
                var message = inbox.Value[0]; var sender = Enumerable.Range(0, workers).Single(candidate => Next(candidate) == worker);
                if (message.GetProperty("sender").GetString() != Id(sender) || message.GetProperty("body").GetString() != Body(sender))
                    throw new Exception("Synthetic inbox leaked another session source");
                var ack = await Call(Id(worker), "switchboard_ack", new { message_id = message.GetProperty("messageId").GetString(), lease_receipt = message.GetProperty("leaseReceipt").GetString() });
                if (ack.Error) throw new Exception("Synthetic fleet ACK failed");
            });
            Check(queue.Overview().Messages.GetValueOrDefault("processed") == workers, "each recipient processes only its intended sourced message through MCP ACK");
            queue.CloseSession("fleet-manager"); await app.StopAsync(token); await app.DisposeAsync(); app = null; await StartAsync();
            queue = app!.Services.GetRequiredService<QueueStore>();
            var replay = await Call(Id(0), "switchboard_send", new { recipient = Id(Next(0)), dedupe_key = "note", body = Body(0) });
            Check(!replay.Error && replay.Value.GetProperty("duplicate").GetBoolean() && replay.Value.GetProperty("messageId").GetString() == receipts[0] && queue.ListRoutes().Count == workers,
                "broker restart retains dedupe and earlier approvals after normal manager close");
            var pending = await Call(Id(0), "switchboard_send", new { recipient = Id(Next(0)), dedupe_key = "pending-before-revoke", body = "cancel on scope revoke" });
            if (pending.Error) throw new Exception("Synthetic pending acceptance failed");
            queue.RevokeManagerScope("scope-0");
            var denied = await Call(Id(0), "switchboard_send", new { recipient = Id(Next(0)), dedupe_key = "after-revoke", body = "denied" });
            var unaffected = await Call(Id(1), "switchboard_send", new { recipient = Id(Next(1)), dedupe_key = "other-project", body = "still authorized" });
            Check(denied.Error && !unaffected.Error && queue.ListRoutes().Count == workers - Group(0).Length &&
                queue.Status(Id(0), pending.Value.GetProperty("messageId").GetString()!).State == "revoked",
                "revocation cancels only the delegated project's routes and pending work across restart");
            Console.WriteLine($"INFO synthetic fleet: 70 workers, 15 projects, 3 harness labels, 8 concurrent requests, {rpcId} actual MCP tool calls in {timer.Elapsed.TotalSeconds:F1}s; no production load/SLA claim");
        }
        finally { if (app is not null) { await app.StopAsync(CancellationToken.None); await app.DisposeAsync(); } }
    }
}
