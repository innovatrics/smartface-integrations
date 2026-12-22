using System.Threading.Tasks;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace Innovatrics.SmartFace.Integrations.AeosDashboards.Infopoint
{
    public sealed class LastLoginInfo
    {
        public DateTime LocalTime { get; init; }
        public long? CarrierId { get; init; }
        public string? FullName { get; init; }
        public string LoginMethod { get; init; } = string.Empty;
        public IReadOnlyList<string> Roles { get; init; } = Array.Empty<string>();
        public bool Ignored { get; init; }
    }

    /// <summary>
    /// Owns the screen sessions (one per controller), builds the screen state and pushes it to the
    /// subscribed browsers (SSE). The browser never decides who is logged in or what may happen: it only renders.
    /// </summary>
    public class InfopointScreenService : IDisposable
    {
        public static readonly JsonSerializerOptions Json = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        private readonly InfopointRegistry registry;
        private readonly IDataOrchestrator orchestrator;
        private readonly LockerAssignmentTracker tracker;
        private readonly DryRunState dryRun;
        private readonly LockerPermissionService permissions;
        private readonly Dictionary<string, IScreenTypeHandler> handlers;
        private readonly ILogger logger;
        private readonly IServiceProvider services;
        private readonly TimeZoneInfo aeosTimeZone;

        private readonly ConcurrentDictionary<string, ScreenSession> sessions = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, LastLoginInfo> lastLogins = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<Guid, Channel<string>>> subscribers = new(StringComparer.OrdinalIgnoreCase);
        private readonly Timer expiryTimer;

        public InfopointScreenService(
            InfopointRegistry registry,
            IDataOrchestrator orchestrator,
            LockerAssignmentTracker tracker,
            DryRunState dryRun,
            LockerPermissionService permissions,
            IEnumerable<IScreenTypeHandler> handlers,
            IServiceProvider services,
            ILogger logger)
        {
            this.permissions = permissions;
            this.services = services;
            this.registry = registry;
            this.orchestrator = orchestrator;
            this.tracker = tracker;
            this.dryRun = dryRun;
            this.handlers = handlers.ToDictionary(h => h.Key, StringComparer.OrdinalIgnoreCase);
            this.logger = logger;
            this.aeosTimeZone = AeosTime.Resolve(registry.Options.AeosTimeZone, logger);
            this.expiryTimer = new Timer(_ => ExpireSessions(), null, 500, 500);
        }

        public TimeZoneInfo AeosTimeZone => aeosTimeZone;
        public IReadOnlyDictionary<string, IScreenTypeHandler> Handlers => handlers;
        public IReadOnlyDictionary<string, LastLoginInfo> LastLogins => lastLogins;
        public DateTime AeosNowLocal => TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, aeosTimeZone);

        public IScreenTypeHandler? HandlerFor(ResolvedController c) =>
            c.ScreenType != null && handlers.TryGetValue(c.ScreenType, out var h) ? h : null;

        // ------------------------------------------------------------------ sessions

        /// <summary>Active (not expired) session of a controller.</summary>
        public ScreenSession? GetSession(string controllerId) =>
            sessions.TryGetValue(controllerId, out var s) && s.ExpiresUtc > DateTime.UtcNow ? s : null;

        /// <summary>
        /// Starts a session (a real AEOS login or a dry-run test login: same rules).
        /// Returns false when ignored because the screen type locks the session and someone is logged in.
        /// </summary>
        public bool StartSession(ResolvedController controller, ScreenSession session, string? fullName, DateTime localTime)
        {
            var handler = HandlerFor(controller);
            var existing = GetSession(controller.ControllerId);

            if (existing != null && handler != null && handler.LockSession)
            {
                // One person at a time: every login (same person or another) is ignored until log out.
                lastLogins[controller.ControllerId] = new LastLoginInfo
                {
                    LocalTime = localTime, CarrierId = session.CarrierId, FullName = fullName,
                    LoginMethod = session.LoginMethod, Roles = session.Roles, Ignored = true
                };
                return false;
            }

            if (existing != null && !existing.LoggedOut && existing.CarrierId == session.CarrierId
                && (session.StartedUtc - existing.StartedUtc) < TimeSpan.FromSeconds(2))
            {
                // Debounce (screen types without a session lock): repeated login of the same person extends the session.
                existing.ExpiresUtc = session.ExpiresUtc;
                Publish(controller.ControllerId);
                return true;
            }

            var pickup = handler?.AutoPickup == true && PreparePickup(controller, handler, session);
            sessions[controller.ControllerId] = session;
            lastLogins[controller.ControllerId] = new LastLoginInfo
            {
                LocalTime = localTime, CarrierId = session.CarrierId, FullName = fullName,
                LoginMethod = session.LoginMethod, Roles = session.Roles
            };
            Publish(controller.ControllerId);
            if (pickup)
            {
                // Resolved lazily: InfopointActionService itself depends on this service.
                _ = services.GetRequiredService<InfopointActionService>().RunPickup(controller, session);
            }
            if (handler?.NeedsLockerPermission == true)
            {
                _ = CheckPermission(controller, handler, session);
            }
            return true;
        }

        /// <summary>
        /// Courier food: the person has lockers here → they open after PickupDelayMs and are released. The session lasts
        /// at least until then (the countdown after the pickup is the normal screen timeout).
        /// </summary>
        private bool PreparePickup(ResolvedController controller, IScreenTypeHandler handler, ScreenSession session)
        {
            if (session.CarrierId is not long me) return false;
            var views = GetLockerViews(controller).Where(l => l.AssignedTo == me).ToList();
            if (views.Count == 0) return false;
            if (handler.PickOneByOne && views.Count > 1)
            {
                // Several parcels: a list, each unlocked by its own button (no automatic pickup).
                session.PickupList = views.Select(ScreenFormat.ToMyLocker).ToList();
                return false;
            }
            var mine = views.Select(l => l.Name).ToList();
            session.PickupLockers = mine;
            session.PickupAtUtc = DateTime.UtcNow.AddMilliseconds(Math.Max(0, registry.Options.PickupDelayMs));
            session.ExpiresUtc = session.PickupAtUtc.Value.AddMilliseconds(controller.ScreenTimeoutMs);
            return true;
        }

        /// <summary>Read-only AEOS lookup right after login; the screen shows "checking" until it lands.</summary>
        private async Task CheckPermission(ResolvedController controller, IScreenTypeHandler handler, ScreenSession session)
        {
            var groupIds = handler.PermissionGroupIds(controller).ToList();
            var sharedIds = handler.SharedPermissionGroupIds(controller).ToList();
            static string Describe(LockerPermission p) => p.CheckFailed ? "check failed" : p.Allowed ? $"allowed ({p.TemplateName})" : "no template";
            if (session.CarrierId == null || (groupIds.Count == 0 && sharedIds.Count == 0))
            {
                session.Permission = LockerPermission.Denied;
                session.SharedPermission = LockerPermission.Denied;
            }
            else
            {
                // One read-only profile lookup for both (personal lockers: claim + shared access).
                var r = await permissions.CheckSets(session.CarrierId.Value, new[] { (IEnumerable<long>)groupIds, sharedIds });
                session.SharedPermission = session.TestSharedPermission ?? r[1];
                session.Permission = r[0];
                logger.Information("[Infopoint] Locker permission on {ControllerId} for carrier {CarrierId}: {Result}{Shared}",
                    controller.ControllerId, session.CarrierId, Describe(r[0]),
                    sharedIds.Count == 0 ? "" : $"; shared lockers: {Describe(session.SharedPermission)}");
            }
            Publish(controller.ControllerId);
        }

        /// <summary>
        /// AEOS reported the native infopoint logout (237). Ends our session only for screen types that follow it
        /// (bike stands do not: their session ends by Log out or by our countdown). Returns true if it ended a session.
        /// </summary>
        public bool OnAeosLogout(ResolvedController controller)
        {
            var handler = HandlerFor(controller);
            if (handler == null || !handler.EndsOnAeosLogout)
            {
                return false;
            }
            if (sessions.TryGetValue(controller.ControllerId, out var s) && !s.LoggedOut)
            {
                s.LoggedOut = true;
                var linger = DateTime.UtcNow.AddMilliseconds(registry.Options.LogoutLingerMs);
                if (linger < s.ExpiresUtc)
                {
                    s.ExpiresUtc = linger;
                }
                Publish(controller.ControllerId);
                return true;
            }
            return false;
        }

        /// <summary>Log out button: ends the session immediately. Only the current session id is accepted.</summary>
        public bool Logout(string controllerId, string sessionId)
        {
            if (sessions.TryGetValue(controllerId, out var s) && s.SessionId == sessionId && sessions.TryRemove(controllerId, out _))
            {
                Publish(controllerId);
                return true;
            }
            return false;
        }

        /// <summary>A locker event during an open session of this controller (shown as the last action).</summary>
        public void RecordAction(string controllerId, long? carrierId, ScreenAction action)
        {
            if (sessions.TryGetValue(controllerId, out var s) && s.ExpiresUtc > DateTime.UtcNow
                && (carrierId == null || s.CarrierId == null || s.CarrierId == carrierId || s.IsMaintainer))
            {
                s.LastAction = action;
            }
            // Locker state changed in any case (free counts on the idle screen).
            Publish(controllerId);
        }

        /// <summary>Restarts the countdown (any interaction, or a result that is shown before the automatic log out).</summary>
        public void RestartCountdown(ResolvedController controller, ScreenSession s)
        {
            s.ExpiresUtc = DateTime.UtcNow.AddMilliseconds(TimeoutFor(controller, s));
        }

        public int TimeoutFor(ResolvedController controller, ScreenSession s) =>
            s.AdminMode ? Math.Max(registry.Options.AdminScreenTimeoutMs, controller.ScreenTimeoutMs) : controller.ScreenTimeoutMs;


        public void ClearAll()
        {
            foreach (var id in sessions.Keys.ToList())
            {
                if (sessions.TryRemove(id, out _)) Publish(id);
            }
        }

        private void ExpireSessions()
        {
            try
            {
                var now = DateTime.UtcNow;
                foreach (var kv in sessions.ToArray())
                {
                    if (kv.Value.ExpiresUtc <= now && !kv.Value.ActionInFlight && sessions.TryRemove(kv.Key, out _))
                    {
                        Publish(kv.Key);
                    }
                }
            }
            catch (Exception ex)
            {
                logger.Warning(ex, "[Infopoint] Session expiry check failed");
            }
        }

        // ------------------------------------------------------------------ lockers / context

        /// <summary>Cached AssignedTo with the dry-run overlay applied (overlay only while DryRun is on).</summary>
        public long EffectiveAssignedTo(AeosLockers l)
        {
            if (registry.Options.DryRun)
            {
                var o = dryRun.Get(l.Id);
                if (o != null) return o.CarrierId;
            }
            return l.AssignedTo;
        }

        /// <summary>Assignment start in AEOS local time, if known (dry-run overlay first).</summary>
        private DateTime? SinceLocal(AeosLockers l, long assignedTo)
        {
            var o = registry.Options.DryRun ? dryRun.Get(l.Id) : null;
            if (o != null)
            {
                return o.CarrierId > 0 ? o.SinceLocal : null;
            }
            return tracker.GetCurrentAssignment(l.Id, assignedTo)?.LocalTime;
        }

        /// <summary>
        /// The person's lockers in groups of OTHER screen types than this controller's (e.g. a food delivery while at a
        /// bike stand). Groups without a customScreen are ignored. From the cache only; never calls AEOS.
        /// </summary>
        public List<OtherLockerTypeDto> BuildOtherLockers(ResolvedController controller, long? carrierId, IReadOnlyList<ResolvedController> all)
        {
            var result = new List<OtherLockerTypeDto>();
            if (carrierId is not long me || me <= 0)
            {
                return result;
            }
            var cache = orchestrator.GetLockerCache();
            var lockerById = cache.Lockers.ToDictionary(l => l.Id);
            var nowLocal = AeosNowLocal;
            var seen = new HashSet<long>();
            // (type, group name): groups with an infopoint screen (customScreen) + the configured screen-less types.
            var sources = registry.GetGroupConfigurations()
                .Select(gc => (type: ScreenTypes.Normalize(gc.CustomScreen), group: gc.GroupName))
                // Controllers that name their screen type (personal lockers): their groups are of that type.
                .Concat(registry.Options.Controllers
                    .Where(oc => !string.IsNullOrWhiteSpace(oc.ScreenType))
                    .SelectMany(oc => (oc.LockerGroups ?? new List<string>()).Select(g => (type: ScreenTypes.Normalize(oc.ScreenType), group: g))))
                .Concat(registry.Options.OtherLockerTypes.SelectMany(o =>
                    (o.LockerGroups ?? new List<string>()).Select(g => (type: OtherLockerKinds.Normalize(o.Type), group: g))))
                .ToList();
            foreach (var (type, groupName) in sources)
            {
                if (type == null || type == controller.ScreenType) continue;
                var group = cache.Groups.FirstOrDefault(g => string.Equals(g.Name, groupName, StringComparison.OrdinalIgnoreCase));
                if (group == null) continue;
                foreach (var id in group.LockerIds)
                {
                    if (!lockerById.TryGetValue(id, out var l) || EffectiveAssignedTo(l) != me || !seen.Add(id)) continue;
                    var since = SinceLocal(l, me);
                    var stand = all.FirstOrDefault(c => c.IsValid && c.Lockers.Any(x => x.Id == id));
                    var entry = result.FirstOrDefault(r => r.Type == type);
                    if (entry == null)
                    {
                        entry = new OtherLockerTypeDto { Type = type };
                        result.Add(entry);
                    }
                    entry.Lockers.Add(new OtherLockerDto
                    {
                        Name = l.Name,
                        Place = stand?.DisplayName ?? (string.IsNullOrWhiteSpace(l.Location) ? group.Name : l.Location),
                        Since = since?.ToString("d MMM HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                        Duration = since.HasValue ? AeosTime.FormatDuration(nowLocal - since.Value) : null
                    });
                }
            }
            // Fixed order, so the icons never jump around.
            return result.OrderBy(r => OtherLockerKinds.Order(r.Type)).ToList();
        }

        public IReadOnlyList<LockerView> GetLockerViews(ResolvedController controller)
        {
            var sizes = registry.GetLockerSizes();
            var nowLocal = AeosNowLocal;
            return controller.Lockers.Select(l =>
            {
                var assignedTo = EffectiveAssignedTo(l);
                var since = SinceLocal(l, assignedTo);
                return new LockerView
                {
                    Id = l.Id,
                    Name = l.Name,
                    Group = controller.LockerGroupNames.TryGetValue(l.Id, out var g) ? g : string.Empty,
                    Shared = controller.SharedLockerIds.Contains(l.Id),
                    Size = sizes.TryGetValue(l.Name, out var size) ? size : "M",
                    AssignedTo = assignedTo,
                    SinceLocal = since,
                    AssignedFor = since.HasValue ? nowLocal - since.Value : null
                };
            }).ToList();
        }

        /// <summary>
        /// The controller's lockers plus the lockers of the same groups that belong to other controllers
        /// (e.g. "your bike lock is at Bike Stand B").
        /// </summary>
        public ScreenContext BuildContext(ResolvedController controller, IReadOnlyList<ResolvedController>? all = null)
        {
            all ??= registry.ResolveAll();
            var cache = orchestrator.GetLockerCache();
            var own = controller.Lockers.Select(l => l.Id).ToHashSet();
            var groupNames = controller.Options.LockerGroups;

            var elsewhere = new List<ElsewhereLocker>();
            foreach (var group in cache.Groups.Where(g => groupNames.Any(n => string.Equals(n, g.Name, StringComparison.OrdinalIgnoreCase))))
            {
                foreach (var id in group.LockerIds)
                {
                    if (own.Contains(id)) continue;
                    var l = cache.Lockers.FirstOrDefault(x => x.Id == id);
                    if (l == null) continue;
                    var stand = all.FirstOrDefault(c => c.IsValid && c.ControllerId != controller.ControllerId && c.Lockers.Any(x => x.Id == id));
                    elsewhere.Add(new ElsewhereLocker { Name = l.Name, AssignedTo = EffectiveAssignedTo(l), StandName = stand?.DisplayName });
                }
            }

            return new ScreenContext
            {
                ControllerName = controller.DisplayName,
                Lockers = GetLockerViews(controller),
                Elsewhere = elsewhere,
                NameOf = id =>
                {
                    var e = cache.Employees.FirstOrDefault(x => x.Id == id);
                    return e == null ? null : $"{e.FirstName} {e.LastName}".Trim();
                }
            };
        }

        // ------------------------------------------------------------------ state

        public ScreenState BuildState(string controllerId)
        {
            var dry = registry.Options.DryRun;
            var controller = registry.Find(controllerId);
            if (controller == null)
            {
                return new ScreenState { ControllerId = controllerId, Mode = "unavailable", Message = "This infopoint is not configured.", DryRun = dry };
            }
            var handler = HandlerFor(controller);
            if (!controller.IsValid || handler == null)
            {
                return new ScreenState
                {
                    ControllerId = controllerId,
                    Title = controller.DisplayName,
                    ScreenType = controller.ScreenType ?? string.Empty,
                    Mode = "unavailable",
                    Message = orchestrator.GetLockerCache().IsLoaded ? "This infopoint is not available." : "Starting up…",
                    DryRun = dry
                };
            }

            var all = registry.ResolveAll();
            var ctx = BuildContext(controller, all);
            var state = new ScreenState
            {
                ControllerId = controller.ControllerId,
                Title = controller.DisplayName,
                ScreenType = controller.ScreenType!,
                DryRun = dry,
                OtherLockersPopupMs = Math.Max(1000, registry.Options.OtherLockersPopupMs)
            };

            var s = GetSession(controller.ControllerId);
            if (s != null)
            {
                state.Mode = "session";
                state.Session = ToDto(s, TimeoutFor(controller, s));
                state.Session.OtherLockers = dry && s.IsTest && dryRun.FakeOtherLockers
                    ? ScreenFormat.FakeOtherLockers(controller.ScreenType!)
                    : BuildOtherLockers(controller, s.CarrierId, all);
                state.View = handler.BuildSessionView(ctx, s);
            }
            else
            {
                state.Mode = "idle";
                state.View = handler.BuildIdleView(ctx);
            }
            return state;
        }

        public static ScreenSessionDto ToDto(ScreenSession s, int totalMs) => new ScreenSessionDto
        {
            SessionId = s.SessionId,
            FirstName = s.FirstName,
            IsMaintainer = s.IsMaintainer,
            LoginMethod = s.LoginMethod,
            RemainingMs = Math.Max(0, (long)(s.ExpiresUtc - DateTime.UtcNow).TotalMilliseconds),
            TotalMs = totalMs,
            LoggedOut = s.LoggedOut,
            LastAction = s.LastAction == null ? null : new ScreenActionDto { Kind = s.LastAction.Kind, Locker = s.LastAction.Locker },
            Pending = s.Pending,
            AdminMode = s.AdminMode,
            AdminSelected = s.AdminSelected,
            AdminResult = s.AdminResult,
            PickupLockers = s.PickupLockers,
            PickupInMs = s.PickupAtUtc.HasValue ? Math.Max(0, (long)(s.PickupAtUtc.Value - DateTime.UtcNow).TotalMilliseconds) : 0,
            Result = s.Result,
            Busy = s.ActionInFlight
        };

        public string Serialize(ScreenState state) => JsonSerializer.Serialize(state, Json);

        // ------------------------------------------------------------------ push (SSE)

        public (Guid id, ChannelReader<string> reader) Subscribe(string controllerId)
        {
            var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(8) { FullMode = BoundedChannelFullMode.DropOldest });
            var id = Guid.NewGuid();
            subscribers.GetOrAdd(controllerId, _ => new ConcurrentDictionary<Guid, Channel<string>>())[id] = channel;
            return (id, channel.Reader);
        }

        public void Unsubscribe(string controllerId, Guid id)
        {
            if (subscribers.TryGetValue(controllerId, out var subs) && subs.TryRemove(id, out var ch))
            {
                ch.Writer.TryComplete();
            }
        }

        public int SubscriberCount(string controllerId) =>
            subscribers.TryGetValue(controllerId, out var subs) ? subs.Count : 0;

        public void Publish(string controllerId)
        {
            if (!subscribers.TryGetValue(controllerId, out var subs) || subs.IsEmpty)
            {
                return;
            }
            string json;
            try
            {
                json = Serialize(BuildState(controllerId));
            }
            catch (Exception ex)
            {
                logger.Warning(ex, "[Infopoint] Building the screen state for {ControllerId} failed", controllerId);
                return;
            }
            foreach (var ch in subs.Values)
            {
                ch.Writer.TryWrite(json);
            }
        }

        public void PublishAll()
        {
            foreach (var id in subscribers.Keys)
            {
                Publish(id);
            }
        }

        public void Dispose()
        {
            expiryTimer.Dispose();
        }
    }
}
