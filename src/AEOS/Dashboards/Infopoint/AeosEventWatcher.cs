using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace Innovatrics.SmartFace.Integrations.AeosDashboards.Infopoint
{
    /// <summary>
    /// ONE watcher for all controllers. Polls AEOS incrementally (GreaterThanId) for infopoint and locker events
    /// and routes them to the screens. READ-ONLY: only findEvent calls.
    /// Logging: empty polls at Debug, one Information line per relevant event (CarrierId only, no names),
    /// throttled Warnings while failing, an Information heartbeat every 10 minutes.
    /// </summary>
    public class AeosEventWatcher : BackgroundService
    {
        private static readonly TimeSpan HeartbeatPeriod = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan FailureLogPeriod = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan QueryWindow = TimeSpan.FromMinutes(15);
        private static readonly int[] BackoffMs = { 1000, 5000, 30000 };

        private readonly IAeosDataAdapter adapter;
        private readonly IDataOrchestrator orchestrator;
        private readonly InfopointRegistry registry;
        private readonly InfopointScreenService screens;
        private readonly LockerAssignmentTracker tracker;
        private readonly ILogger logger;

        private long? lastEventId;
        private DateTime startLocal;
        private long pollsSinceHeartbeat;
        private long eventsSinceHeartbeat;
        private long lastPollMs;
        private bool timeZoneWarned;

        public AeosEventWatcher(
            IAeosDataAdapter adapter,
            IDataOrchestrator orchestrator,
            InfopointRegistry registry,
            InfopointScreenService screens,
            LockerAssignmentTracker tracker,
            ILogger logger)
        {
            this.adapter = adapter;
            this.orchestrator = orchestrator;
            this.registry = registry;
            this.screens = screens;
            this.tracker = tracker;
            this.logger = logger;
        }

        public long? LastEventId => lastEventId;
        public DateTime? LastSuccessfulPollUtc { get; private set; }
        public int ConsecutiveFailures { get; private set; }

        protected override async Task ExecuteAsync(CancellationToken ct)
        {
            if (!registry.Options.Enabled)
            {
                logger.Information("[Infopoint] LockerExperiences is disabled; the AEOS event watcher does not run.");
                return;
            }

            // The screens and the routing need the locker cache.
            while (!orchestrator.IsInitialAeosDataLoaded && !ct.IsCancellationRequested)
            {
                await Task.Delay(1000, ct);
            }
            if (ct.IsCancellationRequested) return;

            registry.LogValidation();
            if (registry.Options.DryRun)
            {
                logger.Warning("[Infopoint] LockerExperiences DryRun is ON: no AEOS writes from infopoints, Test button visible on every screen. Never use in production.");
            }
            screens.PublishAll();

            startLocal = screens.AeosNowLocal;
            await InitializeCursor(ct);
            _ = Task.Run(() => ScanAssignments(ct), ct);

            var heartbeatAt = DateTime.UtcNow + HeartbeatPeriod;
            DateTime? failingSince = null;
            DateTime lastFailureLog = DateTime.MinValue;

            logger.Information("[Infopoint] AEOS event watcher started: every {Ms} ms, from event id {Id}", registry.Options.EventPollingPeriodMs, lastEventId?.ToString() ?? "(none yet)");

            while (!ct.IsCancellationRequested)
            {
                var delay = Math.Max(200, registry.Options.EventPollingPeriodMs);
                try
                {
                    var processed = await PollOnce();
                    pollsSinceHeartbeat++;
                    eventsSinceHeartbeat += processed;
                    LastSuccessfulPollUtc = DateTime.UtcNow;

                    if (failingSince != null)
                    {
                        logger.Information("[Infopoint] AEOS event polling recovered after {Failures} failures / {Seconds:F0} s", ConsecutiveFailures, (DateTime.UtcNow - failingSince.Value).TotalSeconds);
                        failingSince = null;
                    }
                    ConsecutiveFailures = 0;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    ConsecutiveFailures++;
                    failingSince ??= DateTime.UtcNow;
                    if (ConsecutiveFailures == 1 || DateTime.UtcNow - lastFailureLog >= FailureLogPeriod)
                    {
                        logger.Warning("[Infopoint] AEOS event polling failed ({Failures} in a row): {Message}", ConsecutiveFailures, ex.Message);
                        lastFailureLog = DateTime.UtcNow;
                    }
                    delay = BackoffMs[Math.Min(ConsecutiveFailures - 1, BackoffMs.Length - 1)];
                }

                if (DateTime.UtcNow >= heartbeatAt)
                {
                    logger.Information("[Infopoint] Watcher alive: {Polls} polls, {Events} events in the last 10 min, last event id {Id}, last poll {Ms} ms",
                        pollsSinceHeartbeat, eventsSinceHeartbeat, lastEventId, lastPollMs);
                    pollsSinceHeartbeat = 0;
                    eventsSinceHeartbeat = 0;
                    heartbeatAt = DateTime.UtcNow + HeartbeatPeriod;
                }

                try
                {
                    await Task.Delay(delay, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        /// <summary>Start from "now": take the newest event id without processing history.</summary>
        private async Task InitializeCursor(CancellationToken ct)
        {
            for (int attempt = 0; attempt < 5 && !ct.IsCancellationRequested; attempt++)
            {
                try
                {
                    // Wide window: AEOS / AEpu clocks can be minutes off (seen: 3.5 min behind). The cursor is the newest
                    // id, so nothing older is replayed; a narrow window ignored every new login until the skew passed.
                    var recent = await adapter.GetEvents(startLocal - QueryWindow, eventTypeIds: AeosEventTypes.Watched, maxRecords: 1000);
                    lastEventId = recent.Count > 0 ? recent.Max(e => e.Id) : null;
                    return;
                }
                catch (Exception ex)
                {
                    logger.Warning("[Infopoint] Could not read the latest AEOS event id (attempt {Attempt}): {Message}", attempt + 1, ex.Message);
                    await Task.Delay(BackoffMs[Math.Min(attempt, BackoffMs.Length - 1)], ct);
                }
            }
        }

        private async Task<int> PollOnce()
        {
            var sw = Stopwatch.StartNew();
            var nowLocal = screens.AeosNowLocal;
            // With GreaterThanId the window only bounds the search; without an id yet, start at the watcher start.
            // The window only bounds the search (by AEOS timestamps, which may be skewed); new = id above the cursor.
            var from = lastEventId.HasValue ? nowLocal - QueryWindow : startLocal - QueryWindow;
            var events = await adapter.GetEvents(from, eventTypeIds: AeosEventTypes.Watched, greaterThanId: lastEventId, maxRecords: 500);
            lastPollMs = sw.ElapsedMilliseconds;

            if (events.Count == 0)
            {
                logger.Debug("[Infopoint] Poll: no new events ({Ms} ms)", lastPollMs);
                return 0;
            }

            var controllers = registry.ResolveAll();
            var processed = 0;
            foreach (var raw in events.OrderBy(e => e.Id))
            {
                if (lastEventId.HasValue && raw.Id <= lastEventId.Value)
                {
                    continue;
                }
                lastEventId = raw.Id;
                var evt = AeosLockerEvent.From(raw, screens.AeosTimeZone);
                WarnIfTimeZoneLooksWrong(evt);
                Handle(evt, controllers);
                processed++;
            }
            return processed;
        }

        private void Handle(AeosLockerEvent evt, IReadOnlyList<ResolvedController> controllers)
        {
            switch (evt.TypeId)
            {
                case AeosEventTypes.InfopointLogin:
                {
                    var c = registry.FindByInfopoint(controllers, evt);
                    if (c == null)
                    {
                        logger.Debug("[Infopoint] Login {EventId} on {Host} is not mapped to a controller", evt.Id, evt.HostName);
                        return;
                    }
                    var cache = orchestrator.GetLockerCache();
                    var employee = evt.CarrierId.HasValue ? cache.Employees.FirstOrDefault(e => e.Id == evt.CarrierId.Value) : null;
                    var viaFace = evt.IdentifierId.HasValue && cache.BiometricIdentifiers.Any(i => i.Id == evt.IdentifierId.Value);
                    var firstName = !string.IsNullOrWhiteSpace(employee?.FirstName)
                        ? employee!.FirstName
                        : (evt.CarrierFullName ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;

                    var session = new ScreenSession
                    {
                        CarrierId = evt.CarrierId,
                        FirstName = firstName,
                        Roles = evt.CarrierRoles,
                        LoginMethod = viaFace ? "face" : "badge",
                        StartedUtc = DateTime.UtcNow,
                        ExpiresUtc = DateTime.UtcNow.AddMilliseconds(c.ScreenTimeoutMs)
                    };
                    if (screens.StartSession(c, session, evt.CarrierFullName, evt.LocalTime))
                    {
                        logger.Information("[Infopoint] Login on {ControllerId}: carrier {CarrierId} via {Method}, roles {Roles} (event {EventId})",
                            c.ControllerId, evt.CarrierId, session.LoginMethod, string.Join(",", evt.CarrierRoles), evt.Id);
                    }
                    else
                    {
                        logger.Information("[Infopoint] Login on {ControllerId} ignored (session active): carrier {CarrierId} (event {EventId})",
                            c.ControllerId, evt.CarrierId, evt.Id);
                    }
                    break;
                }
                case AeosEventTypes.InfopointLogout:
                {
                    var c = registry.FindByInfopoint(controllers, evt);
                    if (c == null) return;
                    var ended = screens.OnAeosLogout(c);
                    logger.Information("[Infopoint] AEOS infopoint logout on {ControllerId} (event {EventId}){Note}", c.ControllerId, evt.Id,
                        ended ? "" : ": screen session kept (ends by Log out or countdown)");
                    break;
                }
                case AeosEventTypes.LockerAccess:
                {
                    var c = registry.FindByLocker(controllers, evt.LockerId, evt.LockerName);
                    if (c == null) return;
                    screens.RecordAction(c.ControllerId, evt.ExecutorCarrierId ?? evt.CarrierId,
                        new ScreenAction { Kind = "opened", Locker = evt.LockerName ?? string.Empty, AtUtc = evt.UtcTime });
                    logger.Information("[Infopoint] Locker {Locker} opened on {ControllerId} (event {EventId})", evt.LockerName, c.ControllerId, evt.Id);
                    break;
                }
                case AeosEventTypes.LockerOccupied:
                case AeosEventTypes.LockerFreed:
                {
                    var lockerId = ResolveLockerId(evt);
                    if (lockerId == null)
                    {
                        logger.Debug("[Infopoint] Assignment event {EventId}: locker {Locker} not in the cache", evt.Id, evt.LockerName);
                        return;
                    }
                    var occupied = evt.TypeId == AeosEventTypes.LockerOccupied;
                    tracker.Record(lockerId.Value, evt);
                    orchestrator.ApplyLockerAssignment(lockerId.Value, occupied ? evt.CarrierId ?? 0 : 0);

                    var c = registry.FindByLocker(controllers, lockerId, evt.LockerName);
                    if (c != null)
                    {
                        screens.RecordAction(c.ControllerId, evt.CarrierId,
                            new ScreenAction { Kind = occupied ? "assigned" : "freed", Locker = evt.LockerName ?? string.Empty, AtUtc = evt.UtcTime });
                        logger.Information("[Infopoint] Locker {Locker} {Kind} on {ControllerId}: carrier {CarrierId} (event {EventId})",
                            evt.LockerName, occupied ? "assigned" : "freed", c.ControllerId, evt.CarrierId, evt.Id);
                    }
                    break;
                }
            }
        }

        private long? ResolveLockerId(AeosLockerEvent evt)
        {
            var cache = orchestrator.GetLockerCache();
            if (evt.LockerId.HasValue && cache.Lockers.Any(l => l.Id == evt.LockerId.Value))
            {
                return evt.LockerId.Value;
            }
            var name = evt.LockerName;
            if (name == null) return null;
            // Locker names are unique per AEpu; prefer the event's host.
            var byName = cache.Lockers.Where(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
            var match = byName.FirstOrDefault(l => string.Equals(l.HostName, evt.HostName, StringComparison.OrdinalIgnoreCase)) ?? byName.FirstOrDefault();
            return match?.Id;
        }

        /// <summary>Startup look-back: latest 122/192 per locker, for "assigned since".</summary>
        private async Task ScanAssignments(CancellationToken ct)
        {
            var opts = registry.Options;
            var from = startLocal.AddDays(-Math.Max(1, opts.AssignmentLookbackDays));
            tracker.LookbackStartLocal = from;
            try
            {
                var sw = Stopwatch.StartNew();
                var events = await adapter.GetEvents(from, eventTypeIds: AeosEventTypes.Assignment, maxRecords: opts.AssignmentLookbackMaxEvents);
                var applied = 0;
                foreach (var raw in events.OrderBy(e => e.Id))
                {
                    if (ct.IsCancellationRequested) return;
                    var evt = AeosLockerEvent.From(raw, screens.AeosTimeZone);
                    var lockerId = ResolveLockerId(evt);
                    if (lockerId == null) continue;
                    tracker.Record(lockerId.Value, evt);
                    applied++;
                }
                tracker.ScannedEvents = events.Count;
                tracker.ScanCompleted = true;
                if (events.Count >= opts.AssignmentLookbackMaxEvents)
                {
                    logger.Warning("[Infopoint] Assignment look-back hit the limit of {Max} events; older assignments show as unknown", opts.AssignmentLookbackMaxEvents);
                }
                logger.Information("[Infopoint] Assignment look-back: {Count} events since {From:yyyy-MM-dd} ({Applied} applied) in {Ms} ms",
                    events.Count, from, applied, sw.ElapsedMilliseconds);
                screens.PublishAll();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.Warning("[Infopoint] Assignment look-back failed: {Message}. \"Assigned since\" shows as unknown.", ex.Message);
            }
        }

        private bool skewLogged;

        private void WarnIfTimeZoneLooksWrong(AeosLockerEvent evt)
        {
            var skew = DateTime.UtcNow - evt.UtcTime;
            if (!skewLogged && skew.Duration() > TimeSpan.FromMinutes(1) && skew.Duration() <= TimeSpan.FromMinutes(30))
            {
                // Usually the AEOS / AEpu clock (could also be a late event). Logged once per run.
                skewLogged = true;
                logger.Warning("[Infopoint] Event {EventId} is stamped {Seconds:F0} s {Dir} this server's clock: check the time sync (NTP) of AEOS and the AEpus.",
                    evt.Id, skew.Duration().TotalSeconds, skew > TimeSpan.Zero ? "behind" : "ahead of");
            }
            if (timeZoneWarned) return;
            if (skew.Duration() > TimeSpan.FromMinutes(30))
            {
                timeZoneWarned = true;
                logger.Warning("[Infopoint] Event {EventId} looks {Minutes:F0} min off from now. Check AeosDashboards:LockerExperiences:AeosTimeZone ({TimeZone}).",
                    evt.Id, skew.TotalMinutes, screens.AeosTimeZone.Id);
            }
        }
    }
}
