using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Innovatrics.SmartFace.Integrations.AeosDashboards.Infopoint;
using Microsoft.AspNetCore.Mvc;

namespace Innovatrics.SmartFace.Integrations.AeosDashboards
{
    public sealed class ScreenPageModel
    {
        public string ControllerId { get; init; } = string.Empty;
        public string ScreenType { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string InitialStateJson { get; init; } = "{}";
        public bool Preview { get; init; }
        /// <summary>Render the dry-run Test button (decided by the server, never by the page).</summary>
        public bool DryRun { get; init; }
    }

    /// <summary>
    /// Customer screens (/controller/{id}), their live push (SSE), the read-only overview (/controllers)
    /// and the preview gallery. Never calls AEOS: everything comes from the in-memory cache and the event watcher.
    /// </summary>
    [ApiExplorerSettings(IgnoreApi = true)]
    public class InfopointController : Controller
    {
        private readonly InfopointRegistry registry;
        private readonly InfopointScreenService screens;
        private readonly IDataOrchestrator orchestrator;
        private readonly LockerAssignmentTracker tracker;
        private readonly AeosEventWatcher watcher;
        private readonly InfopointActionService actions;
        private readonly DryRunState dryRun;
        private readonly LockerPermissionService permissions;

        public InfopointController(InfopointRegistry registry, InfopointScreenService screens, IDataOrchestrator orchestrator,
            LockerAssignmentTracker tracker, AeosEventWatcher watcher, InfopointActionService actions, DryRunState dryRun, LockerPermissionService permissions,
            Serilog.ILogger logger)
        {
            this.logger = logger;
            this.permissions = permissions;
            this.actions = actions;
            this.dryRun = dryRun;
            this.registry = registry;
            this.screens = screens;
            this.orchestrator = orchestrator;
            this.tracker = tracker;
            this.watcher = watcher;
        }

        private readonly Serilog.ILogger logger;

        private bool FeatureEnabled => registry.Options.Enabled;

        // ------------------------------------------------------------------ customer screen

        [HttpGet("/controller/{controllerId}")]
        public IActionResult Screen(string controllerId)
        {
            if (!FeatureEnabled) return NotFound();

            var state = screens.BuildState(controllerId);
            var model = new ScreenPageModel
            {
                ControllerId = controllerId,
                ScreenType = ScreenTypes.Normalize(state.ScreenType) ?? string.Empty,
                Title = string.IsNullOrEmpty(state.Title) ? controllerId : state.Title,
                InitialStateJson = screens.Serialize(state),
                DryRun = registry.Options.DryRun && registry.Find(controllerId)?.IsValid == true
            };
            if (registry.Find(controllerId) == null)
            {
                Response.StatusCode = 404;
            }
            return View("Screen", model);
        }

        [HttpGet("/controller/{controllerId}/state")]
        public IActionResult State(string controllerId)
        {
            if (!FeatureEnabled) return NotFound();
            return Content(screens.Serialize(screens.BuildState(controllerId)), "application/json");
        }

        /// <summary>Server-sent events: the current state now, then on every change; a ping every 15 s.</summary>
        [HttpGet("/controller/{controllerId}/events")]
        public async Task Events(string controllerId)
        {
            if (!FeatureEnabled)
            {
                Response.StatusCode = 404;
                return;
            }

            Response.Headers["Content-Type"] = "text/event-stream";
            Response.Headers["Cache-Control"] = "no-cache";
            Response.Headers["X-Accel-Buffering"] = "no";

            var ct = HttpContext.RequestAborted;
            var (id, reader) = screens.Subscribe(controllerId);
            try
            {
                await Write("retry: 3000\n\n", ct);
                await Write($"data: {screens.Serialize(screens.BuildState(controllerId))}\n\n", ct);

                while (!ct.IsCancellationRequested)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(15));
                    try
                    {
                        if (!await reader.WaitToReadAsync(timeout.Token))
                        {
                            break;
                        }
                        while (reader.TryRead(out var json))
                        {
                            await Write($"data: {json}\n\n", ct);
                        }
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        await Write(": ping\n\n", ct);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // browser went away
            }
            finally
            {
                screens.Unsubscribe(controllerId, id);
            }
        }

        private async Task Write(string text, CancellationToken ct)
        {
            await Response.Body.WriteAsync(Encoding.UTF8.GetBytes(text), ct);
            await Response.Body.FlushAsync(ct);
        }

        /// <summary>Log out button: ends our screen session (the next login can start). Only the current session id is accepted.</summary>
        [HttpPost("/controller/{controllerId}/logout")]
        public IActionResult Logout(string controllerId, [FromQuery] string sessionId)
        {
            if (!FeatureEnabled) return NotFound();
            return screens.Logout(controllerId, sessionId) ? NoContent() : Conflict();
        }

        /// <summary>
        /// A button on the screen: unlock | release-request | release-confirm | take-request | take-confirm | cancel.
        /// The server re-checks everything; in DryRun nothing reaches AEOS.
        /// </summary>
        [HttpPost("/controller/{controllerId}/action/{op}")]
        public async Task<IActionResult> ScreenAction(string controllerId, string op, [FromQuery] string sessionId, [FromQuery] string? locker = null, [FromQuery] long? carrier = null)
        {
            if (!FeatureEnabled) return NotFound();
            var outcome = await actions.Execute(controllerId, sessionId, op, locker, carrier);
            return outcome.Accepted ? NoContent() : Conflict(new { error = outcome.Error });
        }

        /// <summary>
        /// Maintenance mode "assign to": registered AEOS people matching the typed text (any word of the name or the e-mail
        /// starts with it, accents ignored), max 6, with their e-mail (one person can have several accounts). Only for the open session of a Maintainer in maintenance mode; typing keeps the session alive.
        /// </summary>
        [HttpGet("/controller/{controllerId}/admin/people")]
        public IActionResult AdminPeople(string controllerId, [FromQuery] string sessionId, [FromQuery] string? q = null)
        {
            if (!FeatureEnabled) return NotFound();
            var c = registry.Find(controllerId);
            var s = c == null ? null : screens.GetSession(c.ControllerId);
            if (c == null || s == null || s.SessionId != sessionId || !s.IsMaintainer || !s.AdminMode) return Conflict(new { error = "Not in maintenance mode." });
            screens.RestartCountdown(c, s);
            screens.Publish(c.ControllerId);

            var terms = Fold(q ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (terms.Length == 0 || terms.Sum(t => t.Length) < 2) return Ok(Array.Empty<object>());
            var people = orchestrator.GetLockerCache().Employees
                .Select(e => (e, name: $"{e.FirstName} {e.LastName}".Trim()))
                .Where(x => x.name.Length > 0)
                .Select(x => (x.e, x.name, words: Fold(x.name + " " + (x.e.Email ?? string.Empty).Replace('@', ' ').Replace('.', ' ')).Split(' ', StringSplitOptions.RemoveEmptyEntries)))
                .Where(x => terms.All(t => x.words.Any(w => w.StartsWith(t, StringComparison.Ordinal))))
                .OrderBy(x => x.name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(x => x.e.Email, StringComparer.OrdinalIgnoreCase)
                .Take(30) // the screen pages them, 5 or 6 at a time
                .Select(x => new { carrierId = x.e.Id, name = x.name, email = string.IsNullOrWhiteSpace(x.e.Email) ? null : x.e.Email });
            return Ok(people);
        }

        /// <summary>Lower case without accents ("Štefan" → "stefan").</summary>
        private static string Fold(string text)
        {
            var d = text.Normalize(System.Text.NormalizationForm.FormD);
            var sb = new System.Text.StringBuilder(d.Length);
            foreach (var ch in d)
            {
                if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) != System.Globalization.UnicodeCategory.NonSpacingMark) sb.Append(char.ToLowerInvariant(ch));
            }
            return sb.ToString();
        }

        // ------------------------------------------------------------------ dry run test panel (DryRun only)

        /// <summary>
        /// Test login: behaves exactly like a real AEOS login (same StartSession path, same session lock).
        /// persona = here | other | none | noperm | maintainer | others (has lockers of other screen types)
        /// | multi (parcel screens: more than one locker here; seeded in the dry-run overlay if nobody has); or carrierId.
        /// </summary>
        [HttpPost("/controller/{controllerId}/test/login")]
        public async Task<IActionResult> TestLogin(string controllerId, [FromQuery] string? persona = "here", [FromQuery] long? carrierId = null)
        {
            if (!FeatureEnabled || !registry.Options.DryRun) return NotFound();
            var c = registry.Find(controllerId);
            if (c == null || !c.IsValid) return NotFound();

            var cache = orchestrator.GetLockerCache();
            var ctx = screens.BuildContext(c);
            var here = ctx.Lockers.Where(l => l.AssignedTo > 0).Select(l => l.AssignedTo).ToHashSet();
            var elsewhere = ctx.Elsewhere.Where(l => l.AssignedTo > 0 && l.StandName != null).Select(l => l.AssignedTo).ToHashSet();
            var anyOfGroup = here.Concat(ctx.Elsewhere.Where(l => l.AssignedTo > 0).Select(l => l.AssignedTo)).ToHashSet();

            AeosMember? person;
            List<string>? seeded = null;
            var fakeAccess = false;
            if (carrierId.HasValue)
            {
                person = cache.Employees.FirstOrDefault(e => e.Id == carrierId.Value);
            }
            else if (persona == "here") person = Pick(cache.Employees.Where(e => here.Contains(e.Id)));
            else if (persona == "other") person = Pick(cache.Employees.Where(e => elsewhere.Contains(e.Id) && !here.Contains(e.Id)));
            else if (persona == "multi")
            {
                if (screens.HandlerFor(c)?.PickOneByOne != true && c.ScreenType != ScreenTypes.PersonalLocker) return BadRequest(new { error = "Only on parcel and personal-locker screens." });
                var several = ctx.Lockers.Where(l => l.AssignedTo > 0).GroupBy(l => l.AssignedTo).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
                person = Pick(cache.Employees.Where(e => several.Contains(e.Id)));
                if (person == null)
                {
                    // Nobody has several: give a random person (no locker of these groups) 3 free lockers, one per size
                    // where possible, in the DRY-RUN overlay only. AEOS is never changed.
                    person = Pick(cache.Employees.Where(e => !anyOfGroup.Contains(e.Id) && !string.IsNullOrWhiteSpace(e.FirstName)));
                    var free = ctx.Lockers.Where(l => l.IsFree && !l.Shared).ToList();
                    var picks = free.GroupBy(l => l.Size).Select(g => g.First()).Concat(free).Distinct().Take(3).ToList();
                    if (person == null || picks.Count < 2) return BadRequest(new { error = "Not enough free lockers to seed several lockers." });
                    var now = screens.AeosNowLocal;
                    var ago = new[] { TimeSpan.FromHours(2.5), TimeSpan.FromHours(26), TimeSpan.FromDays(3.2) };
                    for (int i = 0; i < picks.Count; i++) dryRun.SetAssignment(picks[i].Id, person.Id, now - ago[i]);
                    seeded = picks.Select(l => l.Name).ToList();
                    logger.Information("[Infopoint] DRY RUN test: seeded {Count} lockers ({Lockers}) for carrier {CarrierId} on {ControllerId}; AEOS not called",
                        picks.Count, string.Join(", ", seeded), person.Id, c.ControllerId);
                }
            }
            else if (persona == "others")
            {
                // A real person holding lockers of other screen types (from the cache), the most types first.
                var all = registry.ResolveAll();
                var holders = cache.Lockers.Where(l => l.AssignedTo > 0).Select(l => l.AssignedTo).Distinct()
                    .Select(id => (id, types: screens.BuildOtherLockers(c, id, all).Count))
                    .Where(x => x.types > 0)
                    .ToList();
                var best = holders.Count == 0 ? 0 : holders.Max(x => x.types);
                var ids = holders.Where(x => x.types == best).Select(x => x.id).ToHashSet();
                person = Pick(cache.Employees.Where(e => ids.Contains(e.Id)));
            }
            else if (persona == "shared")
            {
                // Personal lockers: a person (no locker here) whose template covers this floor's shared lockers. Few
                // people have that: try some real ones (read-only checks), else give a random person access for this
                // test session only (no AEOS call, nothing stored).
                if (c.SharedGroupIds.Count == 0) return BadRequest(new { error = $"{c.DisplayName} has no shared lockers." });
                person = null;
                foreach (var e in cache.Employees.Where(e => !here.Contains(e.Id)).OrderBy(_ => Random.Shared.Next()).Take(25))
                {
                    var p = await permissions.Check(e.Id, c.SharedGroupIds);
                    if (!p.CheckFailed && p.Allowed) { person = e; break; }
                }
                if (person == null)
                {
                    person = Pick(cache.Employees.Where(e => !here.Contains(e.Id) && !string.IsNullOrWhiteSpace(e.FirstName)));
                    fakeAccess = true;
                }
            }
            else
            {
                // none / maintainer = no locker but allowed (has the locker template); noperm = no locker and not allowed.
                var wantAllowed = persona != "noperm";
                var groupIds = screens.HandlerFor(c)?.PermissionGroupIds(c).ToList() ?? c.LockerGroupIds;
                person = null;
                if (groupIds.Count == 0)
                {
                    // Nothing to check: anyone without a locker here.
                    person = Pick(cache.Employees.Where(e => !anyOfGroup.Contains(e.Id) && !string.IsNullOrWhiteSpace(e.FirstName)));
                }
                else
                {
                    foreach (var e in cache.Employees.Where(e => !anyOfGroup.Contains(e.Id)).OrderBy(_ => Random.Shared.Next()).Take(30))
                    {
                        var p = await permissions.Check(e.Id, groupIds);
                        if (!p.CheckFailed && p.Allowed == wantAllowed) { person = e; break; }
                    }
                }
            }
            if (person == null)
            {
                return BadRequest(new { error = $"Nobody matches '{persona}' at {c.DisplayName}." });
            }

            var session = new ScreenSession
            {
                CarrierId = person.Id,
                FirstName = person.FirstName,
                Roles = persona == "maintainer" ? new[] { "Maintainer", "User" } : new[] { "User" },
                LoginMethod = "test",
                StartedUtc = DateTime.UtcNow,
                ExpiresUtc = DateTime.UtcNow.AddMilliseconds(c.ScreenTimeoutMs),
                IsTest = true,
                TestSharedPermission = fakeAccess ? new LockerPermission { Allowed = true, TemplateName = "DRY RUN test access" } : null
            };
            if (fakeAccess)
            {
                logger.Information("[Infopoint] DRY RUN test: carrier {CarrierId} gets shared-locker access on {ControllerId} for this test session only; AEOS not called",
                    person.Id, c.ControllerId);
            }
            var started = screens.StartSession(c, session, $"{person.FirstName} {person.LastName}".Trim(), screens.AeosNowLocal);
            return Ok(new { started, ignored = !started, carrierId = person.Id, name = $"{person.FirstName} {person.LastName}".Trim(), seeded, fakeAccess });
        }

        private static AeosMember? Pick(IEnumerable<AeosMember> candidates)
        {
            var list = candidates.ToList();
            return list.Count == 0 ? null : list[Random.Shared.Next(list.Count)];
        }

        /// <summary>People for "log in as a specific person" (name search, max 10).</summary>
        [HttpGet("/controller/{controllerId}/test/people")]
        public IActionResult TestPeople(string controllerId, [FromQuery] string? q = null)
        {
            if (!FeatureEnabled || !registry.Options.DryRun) return NotFound();
            var term = (q ?? string.Empty).Trim();
            if (term.Length < 2) return Ok(Array.Empty<object>());
            var people = orchestrator.GetLockerCache().Employees
                .Where(e => $"{e.FirstName} {e.LastName}".Contains(term, StringComparison.OrdinalIgnoreCase))
                .Take(10)
                .Select(e => new { carrierId = e.Id, name = $"{e.FirstName} {e.LastName}".Trim() });
            return Ok(people);
        }

        [HttpPost("/controller/{controllerId}/test/fail-next")]
        public IActionResult TestFailNext(string controllerId, [FromQuery] bool on = true)
        {
            if (!FeatureEnabled || !registry.Options.DryRun) return NotFound();
            dryRun.FailNext = on;
            return Ok(new { failNext = dryRun.FailNext });
        }

        [HttpPost("/controller/{controllerId}/test/fake-others")]
        public IActionResult TestFakeOthers(string controllerId, [FromQuery] bool on = true)
        {
            if (!FeatureEnabled || !registry.Options.DryRun) return NotFound();
            dryRun.FakeOtherLockers = on;
            screens.Publish(controllerId);
            return Ok(new { fakeOthers = dryRun.FakeOtherLockers });
        }

        [HttpPost("/controller/{controllerId}/test/reset")]
        public IActionResult TestReset(string controllerId)
        {
            if (!FeatureEnabled || !registry.Options.DryRun) return NotFound();
            dryRun.Reset();
            screens.ClearAll();
            return Ok(new { reset = true });
        }

        [HttpGet("/controller/{controllerId}/test/status")]
        public IActionResult TestStatus(string controllerId)
        {
            if (!FeatureEnabled || !registry.Options.DryRun) return NotFound();
            return Ok(new { failNext = dryRun.FailNext, fakeOthers = dryRun.FakeOtherLockers, overlayChanges = dryRun.Count });
        }

        // ------------------------------------------------------------------ overview + previews

        [HttpGet("/controllers")]
        public IActionResult Overview()
        {
            if (!FeatureEnabled) return NotFound();

            var cache = orchestrator.GetLockerCache();
            var controllers = registry.ResolveAll();
            var employees = cache.Employees.ToDictionary(e => e.Id);
            var baseUrl = $"{Request.Scheme}://{Request.Host}";

            var model = new OverviewModel
            {
                BaseUrl = baseUrl,
                CacheLoaded = cache.IsLoaded,
                AeosNowLocal = screens.AeosNowLocal,
                AeosTimeZone = screens.AeosTimeZone.Id,
                DryRun = registry.Options.DryRun,
                DryRunChanges = dryRun.Count,
                LookbackStartLocal = tracker.LookbackStartLocal,
                LookbackCompleted = tracker.ScanCompleted,
                WatcherLastEventId = watcher.LastEventId,
                WatcherLastPollUtc = watcher.LastSuccessfulPollUtc,
                WatcherFailures = watcher.ConsecutiveFailures,
                Controllers = controllers.Select(c => new OverviewController
                {
                    Controller = c,
                    Lockers = screens.GetLockerViews(c).Select(l => new OverviewLocker
                    {
                        Locker = l,
                        AssignedToName = l.AssignedTo > 0 && employees.TryGetValue(l.AssignedTo, out var e) ? $"{e.FirstName} {e.LastName}".Trim() : null,
                        LastUsed = c.Lockers.FirstOrDefault(x => x.Id == l.Id)?.LastUsed
                    }).ToList(),
                    LastLogin = screens.LastLogins.TryGetValue(c.ControllerId, out var ll) ? ll : null,
                    Subscribers = screens.SubscriberCount(c.ControllerId)
                }).ToList(),
                Groups = registry.GetGroupConfigurations().Select(g => new OverviewGroup
                {
                    Name = g.GroupName,
                    CustomScreen = g.CustomScreen,
                    CustomScreenKnown = g.CustomScreen == null || ScreenTypes.IsKnown(g.CustomScreen),
                    AeosGroup = cache.Groups.FirstOrDefault(x => string.Equals(x.Name, g.GroupName, StringComparison.OrdinalIgnoreCase)),
                    ControllerIds = controllers.Where(c => c.Options.LockerGroups.Any(x => string.Equals(x, g.GroupName, StringComparison.OrdinalIgnoreCase)))
                        .Select(c => c.ControllerId).ToList()
                }).ToList(),
                LockerHosts = cache.Lockers.GroupBy(l => l.HostName ?? string.Empty)
                    .OrderBy(g => g.Key)
                    .Select(g => (g.Key, g.Count()))
                    .ToList()
            };
            return View("Overview", model);
        }

        [HttpGet("/controllers/preview")]
        public IActionResult PreviewGallery()
        {
            if (!FeatureEnabled) return NotFound();
            return View("PreviewGallery", screens.Handlers.Values.ToList());
        }

        [HttpGet("/controllers/preview/{screenType}/{scenario}")]
        public IActionResult Preview(string screenType, string scenario)
        {
            if (!FeatureEnabled) return NotFound();
            var type = ScreenTypes.Normalize(screenType);
            if (type == null || !screens.Handlers.TryGetValue(type, out var handler)) return NotFound();
            var preview = handler.Previews.FirstOrDefault(p => string.Equals(p.Key, scenario, StringComparison.OrdinalIgnoreCase));
            if (preview == null) return NotFound();

            var state = preview.Build();
            return View("Screen", new ScreenPageModel
            {
                ControllerId = "preview",
                ScreenType = type,
                Title = state.Title,
                InitialStateJson = screens.Serialize(state),
                Preview = true
            });
        }
    }

    public sealed class OverviewModel
    {
        public string BaseUrl { get; init; } = string.Empty;
        public bool CacheLoaded { get; init; }
        public DateTime AeosNowLocal { get; init; }
        public string AeosTimeZone { get; init; } = string.Empty;
        public bool DryRun { get; init; }
        public int DryRunChanges { get; init; }
        public DateTime? LookbackStartLocal { get; init; }
        public bool LookbackCompleted { get; init; }
        public long? WatcherLastEventId { get; init; }
        public DateTime? WatcherLastPollUtc { get; init; }
        public int WatcherFailures { get; init; }
        public List<OverviewController> Controllers { get; init; } = new();
        public List<OverviewGroup> Groups { get; init; } = new();
        public List<(string Host, int Count)> LockerHosts { get; init; } = new();
    }

    public sealed class OverviewController
    {
        public ResolvedController Controller { get; init; } = new();
        public List<OverviewLocker> Lockers { get; init; } = new();
        public LastLoginInfo? LastLogin { get; init; }
        public int Subscribers { get; init; }
    }

    public sealed class OverviewLocker
    {
        public LockerView Locker { get; init; } = new();
        public string? AssignedToName { get; init; }
        public DateTime? LastUsed { get; init; }
    }

    public sealed class OverviewGroup
    {
        public string Name { get; init; } = string.Empty;
        public string? CustomScreen { get; init; }
        public bool CustomScreenKnown { get; init; }
        public AeosLockerGroups? AeosGroup { get; init; }
        public List<string> ControllerIds { get; init; } = new();
    }
}
