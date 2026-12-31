using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Hub.Core;

/// <summary>The hub's local HTTP endpoint (127.0.0.1 only). Refusals are 200 {ok:false}; bad input is 400 {ok:false, why}.</summary>
public sealed class HubHttp
{
    /// <summary>How often an app checks in (every answer says it). "Stop" travels on a check-in's answer and the stopped
    /// app has HubRules.GraceSec (20 s) from the take-over: at 10 s it hears in time and keeps at least 10 s to wrap up.</summary>
    public const int CheckInSec = 10;
    public const int MaxBody = 64 * 1024;

    private readonly WebApplication app;
    private HubHttp(WebApplication app) { this.app = app; }

    /// <summary>docs/APPS.md, the guide for apps (embedded at build time), served at GET /guide.</summary>
    private static readonly Lazy<string> Guide = new(() =>
    {
        using var s = typeof(HubHttp).Assembly.GetManifestResourceStream("APPS.md");
        return s is null ? "# Using the GPU control hub\n\n(the guide is missing from this build)\n" : new StreamReader(s).ReadToEnd();
    });

    /// <summary>How long POST /wait holds the request open while the id still waits.</summary>
    public int WaitHoldSec { get; set; } = 25;

    private sealed record StopBody(int[]? Pids, string[]? Units);
    private sealed record AskBody(string? App, string? Detail, string? Machine, StopBody? Stop, bool OnlyIfFree = false,
        List<string>? Machines = null, Dictionary<string, StopBody>? Stops = null,
        string? Progress = null, int? EtaSec = null, List<NextBody>? Next = null,
        string? Uses = null, double? VramGb = null, double? RamGb = null, string? By = null, bool? Wait = null, List<string>? AnyOf = null);
    private sealed record IdBody(string? Id, StopBody? Stop, string? Progress = null, int? EtaSec = null, List<NextBody>? Next = null);
    /// <summary>A job the app runs next on the machine (Report): detail, and sec when the app knows it.</summary>
    private sealed record NextBody(string? Detail, int? Sec);

    /// <summary>What the claim says it uses (null: the whole machine, nothing said); bad values -> 400.</summary>
    private static Need? NeedOf(string? uses, double? vramGb, double? ramGb)
    {
        if (uses is null && vramGb is null && ramGb is null) return null;
        var u = (uses ?? "all").Trim().ToLowerInvariant() switch
        {
            "all" => Uses.All, "gpu" => Uses.Gpu, "cpu" => Uses.Cpu,
            _ => throw new Bad("uses must be gpu, cpu or all"),
        };
        var n = new Need(u, vramGb, ramGb);
        return n.Problem() is { } why ? throw new Bad(why) : n;
    }

    /// <summary>What the app reported in this body (null when it reported nothing); out of limits -> 400.</summary>
    private static Report? ReportOf(string? progress, int? etaSec, List<NextBody>? next)
    {
        if (progress is null && etaSec is null && next is null) return null;
        var r = new Report(progress?.Trim(), etaSec, next?.Select(n => new QueuedJob((n?.Detail ?? "").Trim(), n?.Sec)).ToList());
        return r.Problem() is { } why ? throw new Bad(why) : r;
    }
    private sealed record NetBody(string? Label, string? Address);
    private sealed record SystemBody(string? Key, string? Name, string? Address, string? User, bool IsNew, List<NetBody>? Networks = null);
    private sealed record CableBody(string? Id, string? Label, string? A, string? AddressA, string? B, string? AddressB, bool IsNew, bool BackupOnly = false);
    private sealed record KeyBody(string? Key);
    private sealed record KindBody(string? Kind, bool Background, bool OwnOrder);
    private sealed record RegisterBody(string? App, string? About, List<KindBody>? Kinds, List<string>? Machines, List<ServiceBody>? Services);
    private sealed record ServiceBody(string? Machine, string? Unit);
    private sealed record ReserveBody(string? App, string? Machine, int Minutes);
    private sealed record LimitBody(decimal Usd, string? By);
    private sealed record HoldBody(string? App, decimal Usd, string? What, int TtlSec);
    private sealed record SpendBody(string? App, decimal Usd, string? What, string? Id);

    private sealed class Bad(string why) : Exception(why);

    private static Machine ParseMachine(HubRules rules, string? s)
    {
        var key = (s ?? "").Trim().ToLowerInvariant();
        return rules.HasMachine(key) ? new Machine(key) : throw new Bad($"no such system: {key}");
    }

    private static string AppName(string? s)
    {
        var a = (s ?? "").Trim();
        if (a.Length is < 1 or > 40) throw new Bad("app must be 1 to 40 characters");
        return a;
    }

    private static StopRecipe Recipe(StopBody? b) => new(b?.Pids ?? Array.Empty<int>(), b?.Units ?? Array.Empty<string>());

    private static async Task<T> Body<T>(HttpContext ctx)
    {
        try { return await JsonSerializer.DeserializeAsync<T>(ctx.Request.Body, HubJson.Options) ?? throw new Bad("empty body"); }
        catch (JsonException) { throw new Bad("the body is not valid JSON"); }
    }

    private static IResult Json(object o, int code = 200) => Results.Json(o, HubJson.Options, statusCode: code);

    public static async Task<HubHttp> Start(HubRules rules, Func<Machine, Reading?> reading, ApiMoney money, int port,
        Func<Machine, Func<GpuProc, string?>>? owners = null, Func<Machine, Func<GpuProc, DateTimeOffset?>>? leftSince = null,
        AppKey? key = null, RouteBook? routes = null, Func<IReadOnlyDictionary<string, bool?>>? pairUp = null, Action<string>? log = null)
    {
        routes ??= new RouteBook();
        pairUp ??= () => new Dictionary<string, bool?>();
        var b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.WebHost.UseKestrel(o =>
        {
            o.Listen(IPAddress.Loopback, port);
            o.Limits.MaxRequestBodySize = MaxBody;
        });
        var app = b.Build();
        var self = new HubHttp(app);
        var hosts = new[] { $"127.0.0.1:{port}", $"localhost:{port}" };

        app.Use(async (ctx, next) =>
        {
            // This PC's programs only: no browser pages (Origin) and no other host names (DNS rebinding).
            if (ctx.Request.Headers.ContainsKey("Origin") || !hosts.Contains(ctx.Request.Host.Value, StringComparer.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 403;
                return;
            }
            // Writes need the app key (AppKey; null = no key, for tests that don't test it).
            if (key is not null && !key.Allows(ctx.Request.Method, ctx.Request.Path.Value ?? "", ctx.Request.Headers[AppKey.Header].FirstOrDefault(), ctx.Request.Headers.UserAgent.ToString()))
            {
                await Json(new { ok = false, why = $"this needs the app key in the {AppKey.Header} header (app-key.txt in the hub's data folder)" }, 401).ExecuteAsync(ctx);
                return;
            }
            try { await next(ctx); }
            catch (Bad e) { await Json(new { ok = false, why = e.Message }, 400).ExecuteAsync(ctx); }
            catch (Microsoft.AspNetCore.Http.BadHttpRequestException e) when (e.StatusCode == 413)
            {
                ctx.Response.StatusCode = 413;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // anything else: into the hub's log and back to the app, instead of an empty 500
                log?.Invoke($"api {ctx.Request.Method} {ctx.Request.Path}: {e.GetType().Name}: {e.Message}");
                if (!ctx.Response.HasStarted) await Json(new { ok = false, why = $"the hub failed: {e.Message}" }, 500).ExecuteAsync(ctx);
            }
        });

        app.MapPost("/ask", async (HttpContext ctx) =>
        {
            var a = await Body<AskBody>(ctx);
            var detail = CardText.WithoutAppName(AppName(a.App), (a.Detail ?? "").Trim());
            if (detail.Length > 80) throw new Bad("detail must be at most 80 characters");
            var report = ReportOf(a.Progress, a.EtaSec, a.Next);
            var need = NeedOf(a.Uses, a.VramGb, a.RamGb);
            var by = string.IsNullOrWhiteSpace(a.By) ? null : a.By.Trim();
            if (by is { Length: > 40 }) throw new Bad("by must be at most 40 characters");
            AskResult r;
            if (a.AnyOf is { Count: > 0 } && a.Machines is { Count: > 0 }) throw new Bad("use anyOf or machines, not both");
            if (a.Machines is { Count: > 1 } && a.Wait == true) throw new Bad("an ask for several machines at once can't wait - use anyOf for any one of them");
            StopBody? StopFor(string key) => a.Stops?.FirstOrDefault(s => string.Equals(s.Key.Trim(), key, StringComparison.OrdinalIgnoreCase)).Value;
            if (a.AnyOf is { Count: > 0 } || a.Wait == true)
            {
                // may wait in the line; anyOf: whichever of these is free first (each one's stop recipe in stops by key)
                var keys = a.AnyOf is { Count: > 0 } any ? any : new List<string> { a.Machines is { Count: 1 } one ? one[0] : a.Machine ?? "" };
                // pids belong to one machine: with several machines only stops[key] counts (as for "machines"), never stop
                var parts = keys.Select(k => ParseMachine(rules, k)).Select(m => new WaitPart(m, Recipe(StopFor(m.Key) ?? (keys.Count == 1 ? a.Stop : null)))).ToList();
                r = await rules.AskAnyAsync(new AskAnyRequest(AppName(a.App), detail, parts, a.Wait == true, a.OnlyIfFree, report, need, by));
            }
            else if (a.Machines is { Count: > 1 })
            {
                // several systems at once: all or none (stops: each system's stop recipe by its key)
                var parts = a.Machines.Select(k => ParseMachine(rules, k))
                    .Select(m => (m, Recipe(a.Stops?.FirstOrDefault(s => string.Equals(s.Key.Trim(), m.Key, StringComparison.OrdinalIgnoreCase)).Value))).ToList();
                r = await rules.AskManyAsync(new AskManyRequest(AppName(a.App), detail, parts, a.OnlyIfFree, report, by));
            }
            else
            {
                var key = a.Machines is { Count: 1 } one ? one[0] : a.Machine;
                var stop = a.Machines is { Count: 1 } && a.Stop is null ? a.Stops?.Values.FirstOrDefault() : a.Stop;
                r = await rules.AskAsync(new AskRequest(AppName(a.App), detail, ParseMachine(rules, key), Recipe(stop), a.OnlyIfFree, report, need, by));
            }
            // liveWait: waitSec is the estimate; POST /wait with the id answers the moment the work may really start
            return Json(new { r.Ok, r.Id, r.WaitSec, r.Busy, r.ReservedBy, r.Until, r.Why, r.HolderDoneBy, r.HolderNext, r.HolderNextSec,
                r.Waiting, r.Place, r.Machine, checkInSec = CheckInSec, liveWait = true });
        });

        app.MapPost("/wait", async (HttpContext ctx) =>
        {
            // Held open (at most WaitHoldSec) while the id waits in the line, and while its turn has started but the turn
            // it took over from is still being stopped; answers at once when the work may start. A hub that is closing
            // answers at once with what it knows (a held request would keep it from closing).
            var c = await Body<IdBody>(ctx);
            var closing = app.Lifetime.ApplicationStopping;
            using var either = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, closing);
            var until = DateTime.UtcNow.AddSeconds(self.WaitHoldSec);
            var w = rules.Wait(c.Id ?? "");
            while ((w.Waiting || (w.Ok && w.WaitSec > 0)) && DateTime.UtcNow < until && !closing.IsCancellationRequested)
            {
                try { await Task.Delay(250, either.Token); }
                catch (OperationCanceledException) when (closing.IsCancellationRequested && !ctx.RequestAborted.IsCancellationRequested) { break; }
                w = rules.Wait(c.Id ?? "");
            }
            return Json(new { w.Ok, w.Waiting, w.Place, w.Machine, w.WaitSec, w.AskAgain, w.Why, w.Stop, checkInSec = CheckInSec });
        });

        app.MapPost("/checkin", async (HttpContext ctx) =>
        {
            var c = await Body<IdBody>(ctx);
            var report = ReportOf(c.Progress, c.EtaSec, c.Next);
            StopRecipe? stop = null;
            if (c.Stop is not null)
            {
                stop = Recipe(c.Stop);
                var g = rules.Snapshot().Grants.FirstOrDefault(x => x.Id == c.Id);
                if (g is not null && await rules.CheckRecipe(g.Machine, stop) is string why) throw new Bad(why);
            }
            var r = rules.CheckIn(c.Id ?? "", stop, report);
            return Json(new { r.Ok, r.Stop, r.AskAgain, r.Why, r.Waiting, r.Place, r.Machine, r.WaitSec, checkInSec = CheckInSec });
        });

        app.MapPost("/done", async (HttpContext ctx) =>
        {
            var c = await Body<IdBody>(ctx);
            return Json(new { ok = rules.Done(c.Id ?? "") });
        });

        app.MapPost("/reserve", async (HttpContext ctx) =>
        {
            var r = await Body<ReserveBody>(ctx);
            var res = rules.Reserve(AppName(r.App), ParseMachine(rules, r.Machine), r.Minutes, byUser: false);
            return Json(new { res.Ok, res.Why, res.Until });
        });

        app.MapDelete("/reserve/{machine}", (string machine, string? app) =>
            Json(new { ok = rules.CancelReserve(ParseMachine(rules, machine), AppName(app)) }));

        app.MapPost("/register", async (HttpContext ctx) =>
        {
            var b = await Body<RegisterBody>(ctx);
            var res = rules.Register(new RegisterRequest(b.App ?? "", b.About ?? "",
                (b.Kinds ?? new()).Select(k => new AppKind(k.Kind ?? "", k.Background, k.OwnOrder)).ToList(), b.Machines ?? new(),
                (b.Services ?? new()).Select(s => new AppService(s.Machine ?? "", s.Unit ?? "")).ToList()));
            return Json(res.Ok ? new { ok = true, rank = (int?)res.Rank, why = (string?)null } : new { ok = false, rank = (int?)null, why = res.Why });
        });

        app.MapGet("/systems", () => Json(SystemsView.Build(rules.Snapshot(), routes, pairUp())));

        // Which address to use for a system: from This PC (default) or from another system (cables between systems).
        app.MapGet("/address", (string? target, string? from) =>
        {
            var d = rules.Snapshot();
            var t = new Machine((target ?? "").Trim().ToLowerInvariant());
            var f = new Machine(string.IsNullOrWhiteSpace(from) ? Machine.Pc.Key : from.Trim().ToLowerInvariant());
            if (t.Key.Length == 0) return Json(new { ok = false, why = "target: a system key" }, 400);
            if (Addressing.Problem(d, t, f) is { } why) return Json(new { ok = false, why }, 400);
            var a = Addressing.Of(d, routes, pairUp(), t, f)!.Value;
            return Json(new { ok = true, address = a.Address, via = a.Via });
        });

        app.MapPost("/systems", async (HttpContext ctx) =>
        {
            var b = await Body<SystemBody>(ctx);
            var nets = b.Networks?.Select(n => new NetAddress(n.Label ?? "", n.Address ?? "")).ToList();
            var res = rules.SaveSystem(new SystemInfo(b.Key ?? "", b.Name ?? "", b.Address ?? "", b.User ?? "", nets), b.IsNew);
            return Json(new { res.Ok, res.Why });
        });

        app.MapPost("/systems/remove", async (HttpContext ctx) =>
        {
            var res = rules.RemoveSystem((await Body<KeyBody>(ctx)).Key ?? "");
            return Json(new { res.Ok, res.Why });
        });

        app.MapPost("/cablelinks", async (HttpContext ctx) =>
        {
            var c = await Body<CableBody>(ctx);
            var res = rules.SaveCableLink(new CableLink(c.Id ?? "", c.Label ?? "", ParseMachine(rules, c.A), c.AddressA ?? "", ParseMachine(rules, c.B), c.AddressB ?? "", c.BackupOnly), c.IsNew);
            return Json(new { res.Ok, res.Why });
        });

        app.MapPost("/cablelinks/remove", async (HttpContext ctx) =>
        {
            var res = rules.RemoveCableLink((await Body<IdBody>(ctx)).Id ?? "");
            return Json(new { res.Ok, res.Why });
        });

        app.MapGet("/apps", () => Json(new { apps = StateView.Apps(rules.Snapshot()) }));

        app.MapGet("/state", () => Json(StateView.Build(rules.Snapshot(), reading, money.Today(), DateTimeOffset.Now, owners, leftSince)));
        app.MapGet("/api", () => Json(money.Today()));
        app.MapGet("/guide", () => Results.Text(Guide.Value, "text/markdown; charset=utf-8"));

        app.MapPost("/api/limit", async (HttpContext ctx) =>
        {
            var b = await Body<LimitBody>(ctx);
            var by = (b.By ?? "").Trim();
            if (by.Length is < 1 or > 40) throw new Bad("by must be 1 to 40 characters");
            (bool Ok, string? Why) r;
            try { r = money.SetLimit(b.Usd, by); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { r = (false, $"the limit couldn't be saved ({e.Message})"); }
            return r.Ok ? Json(new { ok = true }) : Json(new { ok = false, why = r.Why }, 400);
        });

        app.MapPost("/api/hold", async (HttpContext ctx) =>
        {
            var b = await Body<HoldBody>(ctx);
            var r = money.Hold(AppName(b.App), b.Usd, b.What ?? "", b.TtlSec);
            if (r.Ok) return Json(new { ok = true, id = r.Id, leftUsd = r.LeftUsd, until = r.Until });
            var t = money.Today();
            return Json(new { ok = false, why = r.Why, spentUsd = t.SpentUsd, heldUsd = t.HeldUsd, limitUsd = t.LimitUsd });
        });

        app.MapDelete("/api/hold/{id}", (string id) => Json(new { ok = money.Unhold(id) }));

        app.MapPost("/api/spend", async (HttpContext ctx) =>
        {
            var s = await Body<SpendBody>(ctx);
            var r = money.Record(AppName(s.App), s.Usd, s.What ?? "", s.Id);
            return r.Ok ? Json(new { ok = true }) : Json(new { ok = false, why = r.Why }, 400);
        });

        await app.StartAsync();
        return self;
    }

    /// <summary>Stops answering. Requests held open (/wait) are answered at once; anything still running after 3 s is cut.</summary>
    public async Task StopAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await app.StopAsync(limit.Token); }
        catch (Exception) { /* cut after the limit, or the stop itself failed: on to the clean-up either way */ }
        await app.DisposeAsync();
    }
}
