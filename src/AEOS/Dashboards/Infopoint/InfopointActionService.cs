using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Serilog;

namespace Innovatrics.SmartFace.Integrations.AeosDashboards.Infopoint
{
    public sealed class ActionOutcome
    {
        public bool Accepted { get; init; }
        public string? Error { get; init; }
        public static ActionOutcome Ok() => new ActionOutcome { Accepted = true };
        public static ActionOutcome Refused(string error) => new ActionOutcome { Accepted = false, Error = error };
    }

    /// <summary>
    /// Button presses on a customer screen. The browser sends only the action, the session id and (for the picker)
    /// a locker name; everything else is decided and re-checked here.
    ///
    /// Write order:
    ///   1. DryRun=true  → simulated in the in-memory overlay. NEVER an AEOS call, whatever AllowChanges says.
    ///   2. AllowChanges=false → refused ("not available right now").
    ///   3. Locker not in RealWriteLockers → refused (empty list = no real writes at all).
    ///   4. Only then a real AEOS call.
    /// </summary>
    /// <summary>Who a locker is assigned to, with the AEOS locker authorisation network / preset to use.</summary>
    public sealed record AssignTarget(long CarrierId, int NetworkId, long PresetId, string Source);

    public class InfopointActionService
    {
        private readonly InfopointRegistry registry;
        private readonly InfopointScreenService screens;
        private readonly DryRunState dryRun;
        private readonly IAeosDataAdapter adapter;
        private readonly IDataOrchestrator orchestrator;
        private readonly IConfiguration configuration;
        private readonly ILogger logger;

        public InfopointActionService(InfopointRegistry registry, InfopointScreenService screens, DryRunState dryRun,
            IAeosDataAdapter adapter, IDataOrchestrator orchestrator, IConfiguration configuration, ILogger logger)
        {
            this.registry = registry;
            this.screens = screens;
            this.dryRun = dryRun;
            this.adapter = adapter;
            this.orchestrator = orchestrator;
            this.configuration = configuration;
            this.logger = logger;
        }

        public async Task<ActionOutcome> Execute(string controllerId, string sessionId, string action, string? lockerName, long? carrierId = null)
        {
            var c = registry.Find(controllerId);
            if (c == null || !c.IsValid) return ActionOutcome.Refused("Unknown controller.");
            if (c.ScreenType != ScreenTypes.BikeLocks && c.ScreenType != ScreenTypes.CourierDeliveryFood && c.ScreenType != ScreenTypes.CourierDeliveryMail
                && c.ScreenType != ScreenTypes.CloakRoom && c.ScreenType != ScreenTypes.PersonalLocker)
                return ActionOutcome.Refused("This screen has no actions yet.");

            var s = screens.GetSession(c.ControllerId);
            if (s == null || s.SessionId != sessionId) return ActionOutcome.Refused("The session has ended.");
            if (s.CarrierId == null) return ActionOutcome.Refused("Unknown person.");
            if (s.Result != null) return ActionOutcome.Refused("Done; please log out.");

            var ctx = screens.BuildContext(c);
            var me = s.CarrierId.Value;
            var mineHere = ctx.Lockers.Where(l => l.AssignedTo == me).ToList();
            var situation = BikeLocksScreen.Situation(ctx, s);

            LockerView? Mine(string? name) => string.IsNullOrWhiteSpace(name)
                ? (mineHere.Count == 1 ? mineHere[0] : null)
                : mineHere.FirstOrDefault(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase));

            lock (s)
            {
                if (s.ActionInFlight) return ActionOutcome.Refused("Busy.");
            }

            if (action.StartsWith("admin-", StringComparison.Ordinal))
            {
                return await Admin(c, s, ctx, action, lockerName, carrierId);
            }

            if (action == "cancel")
            {
                s.Pending = null;
                screens.RestartCountdown(c, s);
                screens.Publish(c.ControllerId);
                return ActionOutcome.Ok();
            }
            // Courier screens: the pickup is automatic (RunPickup), except several parcels: one by one.
            if (action == "pickup-one") return await PickupOne(c, s, ctx, lockerName);
            var cloak = c.ScreenType == ScreenTypes.CloakRoom;
            var personal = c.ScreenType == ScreenTypes.PersonalLocker;
            if (c.ScreenType != ScreenTypes.BikeLocks && !cloak && !personal) return ActionOutcome.Refused("Unknown action.");
            // Personal lockers: Unlock (their own, or a shared one their template covers), or Claim a free personal one.
            if (personal && action != "unlock" && !action.StartsWith("claim", StringComparison.Ordinal)) return ActionOutcome.Refused("Unknown action.");
            string ClaimWhy() => personal ? PersonalLockerScreen.ClaimSituation(ctx, s) : CloakRoomScreen.Situation(ctx, s);
            // Cloak room: the person's own Unlock / Release, or Claim a locker (no picker).
            if (cloak && action.StartsWith("take", StringComparison.Ordinal)) return ActionOutcome.Refused("Unknown action.");
            if (!cloak && !personal && action.StartsWith("claim", StringComparison.Ordinal)) return ActionOutcome.Refused("Unknown action.");

            switch (action)
            {

                case "release-request":
                {
                    var l = Mine(lockerName);
                    if (l == null) return ActionOutcome.Refused("No locker of yours here.");
                    s.Pending = cloak
                        ? new PendingConfirm { Kind = "release", Locker = l.Name, Title = $"Release {l.Name}?", Text = CloakRoomScreen.ReleaseText(l.Name), ConfirmLabel = "Release" }
                        : new PendingConfirm { Kind = "release", Locker = l.Name };
                    screens.RestartCountdown(c, s);
                    screens.Publish(c.ControllerId);
                    return ActionOutcome.Ok();
                }

                case "claim-request":
                {
                    // Without a locker name: show the free lockers. With one: ask to confirm that locker.
                    var why = ClaimWhy();
                    if (why != "claim" && why != "claim-pick") return ActionOutcome.Refused(why is "this-room" or "has-one" ? "You already have a locker here." : why == "full" ? "No free locker." : why == "limit" ? "You already have the maximum number of lockers." : "You may not claim a locker here.");
                    if (string.IsNullOrWhiteSpace(lockerName))
                    {
                        s.ClaimPicking = true;
                    }
                    else
                    {
                        var l = ctx.Lockers.FirstOrDefault(x => string.Equals(x.Name, lockerName, StringComparison.OrdinalIgnoreCase));
                        if (l == null || !l.IsFree || l.Shared) return ActionOutcome.Refused("This locker is not available.");
                        s.ClaimPicking = true;
                        s.Pending = new PendingConfirm { Kind = "claim", Locker = l.Name, Title = $"Claim {l.Name}?", Text = CloakRoomScreen.ClaimText(l.Name), ConfirmLabel = "Claim" };
                    }
                    screens.RestartCountdown(c, s);
                    screens.Publish(c.ControllerId);
                    return ActionOutcome.Ok();
                }

                case "claim-back":
                    s.ClaimPicking = false;
                    s.Pending = null;
                    screens.RestartCountdown(c, s);
                    screens.Publish(c.ControllerId);
                    return ActionOutcome.Ok();

                case "claim-confirm":
                {
                    if (s.Pending?.Kind != "claim") return ActionOutcome.Refused("Nothing to confirm.");
                    var why = ClaimWhy();
                    if (why != "claim-pick" && why != "claim")
                    {
                        s.Pending = null;
                        screens.Publish(c.ControllerId);
                        return ActionOutcome.Refused(why == "full" ? "No free locker any more." : "You may not claim a locker here.");
                    }
                    var l = ctx.Lockers.FirstOrDefault(x => string.Equals(x.Name, s.Pending.Locker, StringComparison.OrdinalIgnoreCase));
                    if (l == null || !l.IsFree || l.Shared)
                    {
                        // Taken by someone else meanwhile: back to the list.
                        s.Pending = null;
                        screens.Publish(c.ControllerId);
                        return ActionOutcome.Refused("This locker was just taken.");
                    }
                    // Assign first; unlock only once the locker is really theirs.
                    return await Run(c, s, "claimed", l, async () =>
                    {
                        var assigned = await Write("assign", c, s, l);
                        if (!assigned.ok) return assigned;
                        var unlocked = await Write("unlock", c, s, l);
                        return unlocked.ok
                            ? unlocked
                            : (false, $"Locker {l.Name} is now yours, but it could not be unlocked. Log in again and tap Unlock, or contact the reception.");
                    });
                }

                case "take-request":
                {
                    if (situation != "picker") return ActionOutcome.Refused(situation == "this-stand" || situation == "other-stand" ? "You already have a bike lock." : "You may not take a bike lock.");
                    var l = ctx.Lockers.FirstOrDefault(x => string.Equals(x.Name, lockerName, StringComparison.OrdinalIgnoreCase));
                    if (l == null || !l.IsFree) return ActionOutcome.Refused("This locker is not available.");
                    s.Pending = new PendingConfirm { Kind = "take", Locker = l.Name };
                    screens.RestartCountdown(c, s);
                    screens.Publish(c.ControllerId);
                    return ActionOutcome.Ok();
                }

                case "unlock":
                {
                    var l = personal
                        ? PersonalLockerScreen.Usable(ctx, s).FirstOrDefault(x => string.Equals(x.Name, lockerName, StringComparison.OrdinalIgnoreCase))
                        : Mine(lockerName);
                    if (l == null) return ActionOutcome.Refused("No locker of yours here.");
                    return await Run(c, s, "unlocked", l, () => Write("unlock", c, s, l));
                }

                case "release-confirm":
                {
                    if (s.Pending?.Kind != "release") return ActionOutcome.Refused("Nothing to confirm.");
                    var l = Mine(s.Pending.Locker);
                    if (l == null) return ActionOutcome.Refused("No locker of yours here.");
                    if (cloak) return await Run(c, s, "released", l, () => Write("release", c, s, l));
                    // Bike locks: open first, release only once it is open, so nobody gives up a lock with their bike
                    // still locked in it. If it does not open, it stays theirs.
                    return await Run(c, s, "released", l, async () =>
                    {
                        var opened = await Write("unlock", c, s, l);
                        if (!opened.ok) return (false, opened.message ?? $"Could not open {l.Name}. It is still yours. Please try again or contact the reception.");
                        var released = await Write("release", c, s, l);
                        return released.ok ? released : (false, released.message ?? $"{l.Name} is open, but it could not be released. Please contact the reception.");
                    });
                }

                case "take-confirm":
                {
                    if (s.Pending?.Kind != "take") return ActionOutcome.Refused("Nothing to confirm.");
                    if (situation != "picker") return ActionOutcome.Refused("You may not take a bike lock.");
                    var l = ctx.Lockers.FirstOrDefault(x => string.Equals(x.Name, s.Pending.Locker, StringComparison.OrdinalIgnoreCase));
                    if (l == null || !l.IsFree)
                    {
                        // Taken by someone else meanwhile: back to the picker.
                        s.Pending = null;
                        screens.Publish(c.ControllerId);
                        return ActionOutcome.Refused("This locker was just taken.");
                    }
                    // Assign first; unlock only once the locker is really theirs.
                    return await Run(c, s, "taken", l, async () =>
                    {
                        var assigned = await Write("assign", c, s, l);
                        if (!assigned.ok) return assigned;
                        var unlocked = await Write("unlock", c, s, l);
                        return unlocked.ok
                            ? unlocked
                            : (false, $"Locker {l.Name} is now assigned to you, but it could not be unlocked. Log in again and tap Unlock, or contact the reception.");
                    });
                }
            }
            return ActionOutcome.Refused("Unknown action.");
        }

        /// <summary>
        /// Superadmin mode (AEOS role Maintainer): enter / exit, pick a lock, unlock or release ANY lock of this stand.
        /// Both writes need a confirmation that explains what happens; the session stays in superadmin mode afterwards.
        /// </summary>
        private async Task<ActionOutcome> Admin(ResolvedController c, ScreenSession s, ScreenContext ctx, string action, string? lockerName, long? carrierId)
        {
            if (!s.IsMaintainer)
            {
                logger.Warning("[Infopoint] Superadmin action {Action} on {ControllerId} refused: carrier {CarrierId} has no Maintainer role", action, c.ControllerId, s.CarrierId);
                return ActionOutcome.Refused("Maintainers only.");
            }
            if (action != "admin-enter" && !s.AdminMode) return ActionOutcome.Refused(c.ScreenType == ScreenTypes.BikeLocks ? "Not in superadmin mode." : "Not in maintenance mode.");

            LockerView? Find(string? name) => ctx.Lockers.FirstOrDefault(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase));
            string? Holder(LockerView l) => l.IsFree ? null : ctx.NameOf(l.AssignedTo) ?? $"carrier {l.AssignedTo}";

            void Done()
            {
                screens.RestartCountdown(c, s);
                screens.Publish(c.ControllerId);
            }

            switch (action)
            {
                case "admin-enter":
                    s.AdminMode = true;
                    s.AdminSelected = null;
                    s.AdminResult = null;
                    s.Pending = null;
                    logger.Information("[Infopoint] AUDIT {Mode} mode ON on {ControllerId} by carrier {CarrierId}", AdminName(c), c.ControllerId, s.CarrierId);
                    Done();
                    return ActionOutcome.Ok();

                case "admin-exit":
                    s.AdminMode = false;
                    s.AdminSelected = null;
                    s.AdminResult = null;
                    s.Pending = null;
                    Done();
                    return ActionOutcome.Ok();

                case "admin-select":
                {
                    var l = Find(lockerName);
                    if (l == null) return ActionOutcome.Refused("Unknown locker.");
                    s.AdminSelected = l.Name;
                    s.AdminResult = null;
                    Done();
                    return ActionOutcome.Ok();
                }

                case "admin-unlock-request":
                case "admin-release-request":
                {
                    var l = Find(lockerName ?? s.AdminSelected);
                    if (l == null) return ActionOutcome.Refused("Unknown locker.");
                    var release = action == "admin-release-request";
                    if (release && l.Shared) return ActionOutcome.Refused($"{l.Name} is a shared locker: it has no holder to release.");
                    if (release && l.IsFree) return ActionOutcome.Refused($"{l.Name} is already free.");
                    s.AdminSelected = l.Name;
                    s.Pending = new PendingConfirm
                    {
                        Kind = release ? "admin-release" : "admin-unlock",
                        Locker = l.Name,
                        Title = release ? $"Release {l.Name}?" : $"Unlock {l.Name}?",
                        Text = release ? BikeLocksScreen.AdminReleaseText(l.Name, Holder(l)) : BikeLocksScreen.AdminUnlockText(l.Name, Holder(l)),
                        ConfirmLabel = release ? "Release" : "Unlock"
                    };
                    Done();
                    return ActionOutcome.Ok();
                }

                case "admin-assign-request":
                {
                    // Courier screens only: give a free locker to a registered person (then Unlock to put the delivery in).
                    if (screens.HandlerFor(c) is not CourierPickupScreen courier) return ActionOutcome.Refused("Not available here.");
                    var l = Find(lockerName ?? s.AdminSelected);
                    if (l == null) return ActionOutcome.Refused("Unknown locker.");
                    if (!l.IsFree) return ActionOutcome.Refused($"{l.Name} is not free.");
                    var person = carrierId.HasValue ? ctx.NameOf(carrierId.Value) : null;
                    if (person == null) return ActionOutcome.Refused("Unknown person.");
                    // Several accounts can share a name: the confirmation names the e-mail too.
                    var email = orchestrator.GetLockerCache().Employees.FirstOrDefault(e => e.Id == carrierId!.Value)?.Email;
                    if (!string.IsNullOrWhiteSpace(email)) person = $"{person} ({email})";
                    s.AdminSelected = l.Name;
                    s.Pending = new PendingConfirm
                    {
                        Kind = "admin-assign",
                        Locker = l.Name,
                        CarrierId = carrierId,
                        Title = $"Assign {l.Name}?",
                        Text = courier.AssignText(l.Name, person),
                        ConfirmLabel = "Assign"
                    };
                    Done();
                    return ActionOutcome.Ok();
                }

                case "admin-assign-confirm":
                {
                    if (s.Pending?.Kind != "admin-assign" || s.Pending.CarrierId == null) return ActionOutcome.Refused("Nothing to confirm.");
                    var l = Find(s.Pending.Locker);
                    var to = s.Pending.CarrierId.Value;
                    if (l == null) return ActionOutcome.Refused("Unknown locker.");
                    if (!l.IsFree)
                    {
                        s.Pending = null;
                        Done();
                        return ActionOutcome.Refused($"{l.Name} is not free any more.");
                    }
                    var target = await GroupTarget(c, l, to);

                    lock (s)
                    {
                        if (s.ActionInFlight) return ActionOutcome.Refused("Busy.");
                        s.ActionInFlight = true;
                    }
                    s.Pending = null;
                    screens.Publish(c.ControllerId);
                    (bool ok, string? message) result;
                    try
                    {
                        result = target == null
                            ? (false, $"{l.Name} cannot be assigned: its locker group has no AEOS network / preset.")
                            : await Write("assign", c, s, l, target);
                    }
                    catch (Exception ex)
                    {
                        logger.Warning("[Infopoint] Maintenance assign of {Locker} on {ControllerId} failed: {Message}", l.Name, c.ControllerId, ex.Message);
                        result = (false, null);
                    }
                    finally
                    {
                        s.ActionInFlight = false;
                    }
                    s.AdminResult = new ActionResult
                    {
                        Kind = result.ok ? "assigned" : "error",
                        Locker = l.Name,
                        Success = result.ok,
                        Message = result.ok ? null : result.message ?? $"Could not assign {l.Name}.",
                        DryRun = registry.Options.DryRun
                    };
                    logger.Information("[Infopoint] AUDIT {Mode} maintenance assign locker {Locker} to carrier {To} on {ControllerId} by carrier {CarrierId}: {Result}",
                        registry.Options.DryRun ? "DRY RUN" : "REAL", l.Name, to, c.ControllerId, s.CarrierId, result.ok ? "ok" : "failed");
                    Done();
                    return ActionOutcome.Ok();
                }

                case "admin-unlock-confirm":
                case "admin-release-confirm":
                {
                    var kind = action == "admin-release-confirm" ? "admin-release" : "admin-unlock";
                    if (s.Pending?.Kind != kind) return ActionOutcome.Refused("Nothing to confirm.");
                    var l = Find(s.Pending.Locker);
                    if (l == null) return ActionOutcome.Refused("Unknown locker.");
                    var release = kind == "admin-release";
                    if (release && l.IsFree)
                    {
                        s.Pending = null;
                        Done();
                        return ActionOutcome.Refused($"{l.Name} is already free.");
                    }

                    lock (s)
                    {
                        if (s.ActionInFlight) return ActionOutcome.Refused("Busy.");
                        s.ActionInFlight = true;
                    }
                    s.Pending = null;
                    screens.Publish(c.ControllerId);

                    var holderId = l.AssignedTo;
                    (bool ok, string? message) result;
                    try
                    {
                        result = await Write(release ? "release" : "unlock", c, s, l);
                    }
                    catch (Exception ex)
                    {
                        logger.Warning("[Infopoint] Superadmin {Kind} of {Locker} on {ControllerId} failed: {Message}", kind, l.Name, c.ControllerId, ex.Message);
                        result = (false, null);
                    }
                    finally
                    {
                        s.ActionInFlight = false;
                    }

                    s.AdminResult = new ActionResult
                    {
                        Kind = result.ok ? (release ? "released" : "unlocked") : "error",
                        Locker = l.Name,
                        Success = result.ok,
                        Message = result.ok ? null : result.message ?? (release ? $"Could not release {l.Name}." : $"Could not unlock {l.Name}."),
                        DryRun = registry.Options.DryRun
                    };
                    logger.Information("[Infopoint] AUDIT {Mode} {Admin} {Kind} locker {Locker} (held by {Holder}) on {ControllerId} by carrier {CarrierId}: {Result}",
                        registry.Options.DryRun ? "DRY RUN" : "REAL", AdminName(c), release ? "release" : "unlock", l.Name, l.Shared ? "nobody: shared locker" : holderId > 0 ? $"carrier {holderId}" : "nobody", c.ControllerId, s.CarrierId, result.ok ? "ok" : "failed");
                    Done();
                    return ActionOutcome.Ok();
                }
            }
            return ActionOutcome.Refused("Unknown action.");
        }

        /// <summary>
        /// Several parcels: unlock one of the person's lockers (and release it once open). When the last one is open the
        /// result shows and the countdown logs the person out; until then each tap restarts the countdown.
        /// </summary>
        private async Task<ActionOutcome> PickupOne(ResolvedController c, ScreenSession s, ScreenContext ctx, string? lockerName)
        {
            if (screens.HandlerFor(c) is not CourierPickupScreen || s.PickupList == null) return ActionOutcome.Refused("Unknown action.");
            var item = s.PickupList.FirstOrDefault(x => string.Equals(x.Name, lockerName, StringComparison.OrdinalIgnoreCase));
            if (item == null) return ActionOutcome.Refused("Not one of your lockers.");
            if (s.PickupOpened.Contains(item.Name)) return ActionOutcome.Refused($"{item.Name} is already open.");
            var me = s.CarrierId!.Value;

            lock (s)
            {
                if (s.ActionInFlight) return ActionOutcome.Refused("Busy.");
                s.ActionInFlight = true;
            }
            s.PickupNote = null;
            screens.Publish(c.ControllerId);

            bool opened = false, released = false;
            string? error = null;
            try
            {
                var l = ctx.Lockers.FirstOrDefault(x => x.Name == item.Name);
                if (l == null || l.AssignedTo != me)
                {
                    error = $"{item.Name} is not assigned to you any more. Please contact the reception.";
                }
                else
                {
                    var u = await Write("unlock", c, s, l);
                    opened = u.ok;
                    if (!opened) error = u.message ?? $"Could not open {item.Name}. Please try again or contact the reception.";
                    else released = (await Write("release", c, s, l)).ok;
                }
            }
            catch (Exception ex)
            {
                logger.Warning("[Infopoint] Parcel pickup of {Locker} on {ControllerId} failed: {Message}", item.Name, c.ControllerId, ex.Message);
                error = $"Could not open {item.Name}. Please contact the reception.";
            }
            finally
            {
                s.ActionInFlight = false;
            }

            if (opened) s.PickupOpened.Add(item.Name);
            s.PickupNote = new ActionResult
            {
                Kind = !opened ? "error" : released ? "picked-up" : "picked-up-not-released",
                Locker = item.Name,
                Success = opened,
                Message = !opened ? error : released ? null : $"{item.Name} could not be marked as free; the reception will do it.",
                DryRun = registry.Options.DryRun
            };
            if (s.PickupList.All(x => s.PickupOpened.Contains(x.Name)))
            {
                s.Result = new ActionResult { Kind = "picked-up", Locker = string.Join(", ", s.PickupList.Select(x => x.Name)), Success = true, DryRun = registry.Options.DryRun };
            }
            screens.RestartCountdown(c, s);
            screens.Publish(c.ControllerId);
            logger.Information("[Infopoint] AUDIT {Mode} parcel pickup {Locker} ({Index} of {Count}) on {ControllerId} by carrier {CarrierId}: {Result}",
                registry.Options.DryRun ? "DRY RUN" : "REAL", item.Name, s.PickupOpened.Count, s.PickupList.Count, c.ControllerId, me,
                !opened ? "failed" : released ? "opened + released" : "opened, not released");
            return ActionOutcome.Ok();
        }

        /// <summary>Name of the Maintainer mode in logs: "superadmin" on bike stands, "maintenance" on courier screens.</summary>
        private static string AdminName(ResolvedController c) => c.ScreenType == ScreenTypes.BikeLocks ? "superadmin" : "maintenance";

        /// <summary>
        /// Network / preset of the locker's group (from the cached AEOS locker templates, as Locker Management uses them),
        /// so a maintainer can assign to anyone, whatever that person's own templates are.
        /// </summary>
        private async Task<AssignTarget?> GroupTarget(ResolvedController c, LockerView l, long carrierId)
        {
            var analytics = await orchestrator.GetLockerAnalytics();
            var group = analytics?.Groups?.FirstOrDefault(g => g.AllLockers != null && g.AllLockers.Any(x => x.Id == l.Id));
            if (group?.LockerAuthorisationGroupNetworkId == null || group.LockerAuthorisationPresetId == null)
            {
                logger.Warning("[Infopoint] Maintenance assign of {Locker} on {ControllerId}: group {Group} has no network / preset", l.Name, c.ControllerId, group?.Name);
                return null;
            }
            return new AssignTarget(carrierId, group.LockerAuthorisationGroupNetworkId.Value, group.LockerAuthorisationPresetId.Value, $"group {group.Name}");
        }

        /// <summary>
        /// Courier food pickup, started at login: wait PickupDelayMs, then for each of the person's lockers here unlock and
        /// (only if it opened) release. The result stays for the countdown, then the person is logged out.
        /// Log out before the delay = nothing happens.
        /// </summary>
        public async Task RunPickup(ResolvedController c, ScreenSession s)
        {
            try
            {
                var wait = s.PickupAtUtc.HasValue ? s.PickupAtUtc.Value - DateTime.UtcNow : TimeSpan.Zero;
                if (wait > TimeSpan.Zero) await Task.Delay(wait);
                if (screens.GetSession(c.ControllerId)?.SessionId != s.SessionId || s.PickupLockers == null || s.CarrierId == null) return;

                lock (s)
                {
                    if (s.ActionInFlight) return;
                    s.ActionInFlight = true;
                }
                screens.Publish(c.ControllerId);

                var me = s.CarrierId.Value;
                var opened = new System.Collections.Generic.List<string>();
                var notReleased = new System.Collections.Generic.List<string>();
                string? error = null;
                try
                {
                    var ctx = screens.BuildContext(c);
                    foreach (var name in s.PickupLockers)
                    {
                        var l = ctx.Lockers.FirstOrDefault(x => x.Name == name);
                        if (l == null || l.AssignedTo != me) { error ??= $"{name} is not assigned to you any more. Please contact the reception."; continue; }
                        var unlocked = await Write("unlock", c, s, l);
                        if (!unlocked.ok) { error ??= unlocked.message ?? $"Could not open {name}. Please contact the reception."; continue; }
                        opened.Add(name);
                        var released = await Write("release", c, s, l);
                        if (!released.ok) notReleased.Add(name);
                    }
                }
                catch (Exception ex)
                {
                    logger.Warning("[Infopoint] Pickup on {ControllerId} failed: {Message}", c.ControllerId, ex.Message);
                    error ??= "Something went wrong. Please contact the reception.";
                }
                finally
                {
                    s.ActionInFlight = false;
                }

                var names = string.Join(", ", opened.Count > 0 ? opened : s.PickupLockers);
                s.Result = new ActionResult
                {
                    Kind = opened.Count == 0 ? "error" : notReleased.Count > 0 ? "picked-up-not-released" : "picked-up",
                    Locker = names,
                    Success = opened.Count > 0,
                    Message = opened.Count == 0 ? error : notReleased.Count > 0 ? $"{string.Join(", ", notReleased)} could not be marked as free; the reception will do it." : error,
                    DryRun = registry.Options.DryRun
                };
                s.PickupAtUtc = null;
                screens.RestartCountdown(c, s);
                screens.Publish(c.ControllerId);
                logger.Information("[Infopoint] AUDIT {Mode} {Kind} pickup {Lockers} on {ControllerId} by carrier {CarrierId}: opened {Opened}, not released {NotReleased}",
                    registry.Options.DryRun ? "DRY RUN" : "REAL", c.ScreenType == ScreenTypes.CourierDeliveryMail ? "parcel" : "food", string.Join(", ", s.PickupLockers), c.ControllerId, me, opened.Count, notReleased.Count);
            }
            catch (Exception ex)
            {
                logger.Warning(ex, "[Infopoint] Pickup on {ControllerId} failed", c.ControllerId);
            }
        }

        /// <summary>Runs one action: busy → write → result → countdown → (automatic log out by expiry).</summary>
        private async Task<ActionOutcome> Run(ResolvedController c, ScreenSession s, string kind, LockerView l, Func<Task<(bool ok, string? message)>> write)
        {
            lock (s)
            {
                if (s.ActionInFlight) return ActionOutcome.Refused("Busy.");
                s.ActionInFlight = true;
            }
            s.Pending = null;
            screens.Publish(c.ControllerId);

            (bool ok, string? message) result;
            try
            {
                result = await write();
            }
            catch (Exception ex)
            {
                logger.Warning("[Infopoint] {Kind} of {Locker} on {ControllerId} failed: {Message}", kind, l.Name, c.ControllerId, ex.Message);
                result = (false, null);
            }
            finally
            {
                s.ActionInFlight = false;
            }

            s.Result = new ActionResult
            {
                Kind = result.ok ? kind : "error",
                Locker = l.Name,
                Success = result.ok,
                Message = result.ok ? null : result.message ?? ErrorText(kind, l.Name),
                DryRun = registry.Options.DryRun
            };
            // The result stays for the countdown, then the expiry logs the person out.
            screens.RestartCountdown(c, s);
            screens.Publish(c.ControllerId);

            logger.Information("[Infopoint] AUDIT {Mode} {Kind} locker {Locker} on {ControllerId} by carrier {CarrierId}: {Result}",
                registry.Options.DryRun ? "DRY RUN" : "REAL", kind, l.Name, c.ControllerId, s.CarrierId, result.ok ? "ok" : "failed");
            return ActionOutcome.Ok();
        }

        private static string ErrorText(string kind, string locker) => kind switch
        {
            "unlocked" => $"Could not unlock {locker}. Please contact the reception.",
            "released" => $"Could not release {locker}. Please contact the reception.",
            "taken" => $"Could not give you {locker}. Please contact the reception.",
            "claimed" => $"Could not give you {locker}. Please contact the reception.",
            _ => "Something went wrong. Please contact the reception."
        };

        /// <summary>One write (unlock | release | assign) in the order: dry run → AllowChanges → allow-list → AEOS.</summary>
        private async Task<(bool ok, string? message)> Write(string op, ResolvedController c, ScreenSession s, LockerView l, AssignTarget? target = null)
        {
            var opts = registry.Options;
            // Assign: to the given person (maintenance), else to the logged-in person with their own locker template (bike).
            if (op == "assign" && target == null)
            {
                var p = s.Permission;
                if (p?.Allowed == true && p.NetworkId != null && p.PresetId != null && s.CarrierId != null)
                {
                    target = new AssignTarget(s.CarrierId.Value, p.NetworkId.Value, p.PresetId.Value, $"template {p.TemplateName}");
                }
            }

            if (opts.DryRun)
            {
                await Task.Delay(400); // feel of a real call
                if (dryRun.ConsumeFailNext())
                {
                    logger.Information("[Infopoint] DRY RUN: {Op} {Locker} → simulated FAILURE", op, l.Name);
                    return (false, null);
                }
                if (op == "assign" && target == null)
                {
                    logger.Information("[Infopoint] DRY RUN: assign {Locker} refused: no locker template network/preset", l.Name);
                    return (false, null);
                }
                var now = screens.AeosNowLocal;
                if (op == "release") dryRun.SetAssignment(l.Id, 0, now);
                if (op == "assign") dryRun.SetAssignment(l.Id, target!.CarrierId, now);
                if (op == "assign")
                    logger.Information("[Infopoint] DRY RUN: would assign locker {Locker} (id {LockerId}) to carrier {CarrierId} with network {NetworkId}, preset {PresetId} ({Source}); AEOS not called",
                        l.Name, l.Id, target!.CarrierId, target.NetworkId, target.PresetId, target.Source);
                else
                    logger.Information("[Infopoint] DRY RUN: would {Op} locker {Locker} (id {LockerId}) for carrier {CarrierId}; AEOS not called", op, l.Name, l.Id, s.CarrierId);
                return (true, null);
            }

            if (!configuration.GetValue<bool>("AeosDashboards:AllowChanges"))
            {
                logger.Information("[Infopoint] {Op} {Locker} refused: AllowChanges=false", op, l.Name);
                return (false, "This action is not available right now.");
            }

            var allowed = opts.RealWriteLockers ?? new System.Collections.Generic.List<string>();
            if (!allowed.Contains("*") && !allowed.Any(x => string.Equals(x, l.Name, StringComparison.OrdinalIgnoreCase)))
            {
                logger.Warning("[Infopoint] {Op} {Locker} refused: not in LockerExperiences:RealWriteLockers", op, l.Name);
                return (false, "This action is not available right now.");
            }

            switch (op)
            {
                case "unlock":
                    return (await adapter.UnlockLocker(l.Id), null);
                case "release":
                {
                    var ok = await adapter.ReleaseLocker(l.Id);
                    if (ok) orchestrator.ApplyLockerAssignment(l.Id, 0);
                    return (ok, null);
                }
                case "assign":
                {
                    if (target == null)
                    {
                        logger.Warning("[Infopoint] assign {Locker} refused: no locker template network/preset for carrier {CarrierId}", l.Name, s.CarrierId);
                        return (false, null);
                    }
                    var ok = await adapter.AssignLocker(l.Id, target.CarrierId, target.NetworkId, target.PresetId);
                    if (ok) orchestrator.ApplyLockerAssignment(l.Id, target.CarrierId);
                    return (ok, null);
                }
            }
            return (false, null);
        }
    }
}
