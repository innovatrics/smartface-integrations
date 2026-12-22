using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Innovatrics.SmartFace.Integrations.AeosDashboards.Infopoint
{
    /// <summary>
    /// One screen type: builds the type-specific "view" part of the screen state and its preview scenarios.
    /// Adding a type = a new handler + a new partial in Views/Infopoint + registration in Program.cs.
    /// Read-only for now: no handler performs an AEOS action.
    /// </summary>
    public interface IScreenTypeHandler
    {
        string Key { get; }
        string DisplayName { get; }

        /// <summary>One person at a time: while a session is open, other logins on this controller are ignored until log out.</summary>
        bool LockSession { get; }

        /// <summary>Whether the native AEOS infopoint logout (237) ends our screen session.</summary>
        bool EndsOnAeosLogout { get; }
        /// <summary>Check right after login whether the person may take a locker of this controller (AEOS locker template).</summary>
        bool NeedsLockerPermission => false;
        /// <summary>Locker groups the permission check covers (default: all groups of the controller).</summary>
        IEnumerable<long> PermissionGroupIds(ResolvedController c) => c.LockerGroupIds;
        /// <summary>Shared groups checked separately (personal lockers); empty = none.</summary>
        IEnumerable<long> SharedPermissionGroupIds(ResolvedController c) => Array.Empty<long>();
        /// <summary>Courier food: lockers assigned to the person open automatically after login and are released.</summary>
        bool AutoPickup => false;
        /// <summary>With more than one locker: a list to unlock one by one instead of the automatic pickup (parcels).</summary>
        bool PickOneByOne => false;

        object BuildIdleView(ScreenContext ctx);
        object BuildSessionView(ScreenContext ctx, ScreenSession session);
        IReadOnlyList<ScreenPreview> Previews { get; }
    }

    public sealed class ScreenPreview
    {
        public string Key { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public Func<ScreenState> Build { get; init; } = () => new ScreenState();
    }

    internal static class ScreenFormat
    {
        public static MyLockerDto ToMyLocker(LockerView l) => new MyLockerDto
        {
            Name = l.Name,
            Size = l.Size,
            Since = l.SinceLocal?.ToString("d MMM HH:mm", CultureInfo.InvariantCulture),
            Duration = l.AssignedFor.HasValue ? AeosTime.FormatDuration(l.AssignedFor.Value) : null
        };

        public static List<MyLockerDto> Mine(IReadOnlyList<LockerView> lockers, ScreenSession s) =>
            s.CarrierId.HasValue
                ? lockers.Where(l => l.AssignedTo == s.CarrierId.Value).Select(ToMyLocker).ToList()
                : new List<MyLockerDto>();

        public static string SizeLabel(string size) => size.ToUpperInvariant() switch
        {
            "S" => "Small",
            "M" => "Medium",
            "L" => "Large",
            "XL" => "Extra large",
            _ => size
        };

        public static List<SizeCountDto> BySize(IReadOnlyList<LockerView> lockers)
        {
            var order = new[] { "S", "M", "L", "XL" };
            return lockers
                .GroupBy(l => l.Size.ToUpperInvariant())
                .OrderBy(g => Array.IndexOf(order, g.Key) is var i && i < 0 ? 99 : i)
                .Select(g => new SizeCountDto { Size = g.Key, Label = SizeLabel(g.Key), Free = g.Count(l => l.IsFree), Total = g.Count() })
                .ToList();
        }

        /// <summary>
        /// Superadmin / maintenance list (AEOS role Maintainer): every locker of the controller with who has it; the
        /// picked one gets its actions (the screen type decides which).
        /// </summary>
        public static object AdminView(ScreenContext ctx, ScreenSession s)
        {
            object Row(LockerView l) => new
            {
                name = l.Name,
                free = l.IsFree && !l.Shared,
                size = l.Size,
                shared = l.Shared,
                holder = l.Shared ? $"Shared: {l.Group}" : l.IsFree ? null : ctx.NameOf(l.AssignedTo) ?? $"Carrier {l.AssignedTo}",
                since = l.SinceLocal?.ToString("d MMM HH:mm", CultureInfo.InvariantCulture),
                duration = l.AssignedFor.HasValue ? AeosTime.FormatDuration(l.AssignedFor.Value) : null
            };
            var selected = ctx.Lockers.FirstOrDefault(l => string.Equals(l.Name, s.AdminSelected, StringComparison.OrdinalIgnoreCase));
            return new
            {
                situation = "admin",
                lockers = ctx.Lockers.Select(Row).ToList(),
                selected = selected == null ? null : Row(selected),
                free = ctx.Lockers.Count(l => l.IsFree && !l.Shared),
                total = ctx.Lockers.Count
            };
        }

        // ---------- fake data for previews (no real people) ----------

        public static List<LockerView> FakeLockers(string prefix, int count, int assigned, Func<int, string>? size = null, long me = 0, string? mine = null, TimeSpan? mineFor = null)
        {
            var list = new List<LockerView>();
            var now = DateTime.Now;
            for (int i = 1; i <= count; i++)
            {
                var name = $"{prefix}{i:00}";
                var isMine = mine != null && name == mine;
                var forSpan = isMine ? mineFor ?? TimeSpan.FromHours(30) : TimeSpan.FromHours(i * 5 + 2);
                list.Add(new LockerView
                {
                    Id = i,
                    Name = name,
                    Size = size?.Invoke(i) ?? "M",
                    AssignedTo = isMine ? me : (i <= assigned ? 1000 + i : 0),
                    SinceLocal = isMine || i <= assigned ? now - forSpan : null,
                    AssignedFor = isMine || i <= assigned ? forSpan : null
                });
            }
            return list;
        }

        public static ScreenSession FakeSession(string firstName, long carrierId, bool maintainer = false, string method = "face", ScreenAction? action = null, int remainingMs = 7000) => new ScreenSession
        {
            Permission = new LockerPermission { Allowed = true, NetworkId = 0, PresetId = 0, TemplateName = "Bike Locks" },
            CarrierId = carrierId,
            FirstName = firstName,
            Roles = maintainer ? new[] { "Maintainer", "User" } : new[] { "User" },
            LoginMethod = method,
            StartedUtc = DateTime.UtcNow.AddMilliseconds(remainingMs - 10000),
            ExpiresUtc = DateTime.UtcNow.AddMilliseconds(remainingMs),
            LastAction = action
        };

        public static ScreenState Preview(string type, string title, IScreenTypeHandler h, IReadOnlyList<LockerView> lockers, ScreenSession? s,
            IReadOnlyList<ElsewhereLocker>? elsewhere = null, Func<long, string?>? nameOf = null)
        {
            var ctx = new ScreenContext { ControllerName = title, Lockers = lockers, Elsewhere = elsewhere ?? Array.Empty<ElsewhereLocker>(), NameOf = nameOf ?? (_ => null) };
            var state = new ScreenState
            {
                ControllerId = "preview",
                Title = title,
                ScreenType = type,
                Mode = s == null ? "idle" : "session",
                Preview = true,
                View = s == null ? h.BuildIdleView(ctx) : h.BuildSessionView(ctx, s)
            };
            if (s != null)
            {
                state.Session = InfopointScreenService.ToDto(s, s.AdminMode ? 60000 : 10000);
                state.Session.OtherLockers = FakeOtherLockers(type);
            }
            return state;
        }

        /// <summary>Fake "your other lockers" for previews and the dry-run tool: one of each type except the screen's own.</summary>
        public static List<OtherLockerTypeDto> FakeOtherLockers(string type)
        {
            var all = new[]
            {
                new OtherLockerTypeDto { Type = ScreenTypes.BikeLocks, Lockers = { new OtherLockerDto { Name = "B-08", Place = "Bike Stand B", Since = "18 Dec 07:42", Duration = "3d 2h 10m" } } },
                new OtherLockerTypeDto { Type = ScreenTypes.CourierDeliveryMail, Lockers = { new OtherLockerDto { Name = "1B-17", Place = "Courier Items", Since = "21 Dec 09:15", Duration = "2h 35m" } } },
                new OtherLockerTypeDto { Type = ScreenTypes.CourierDeliveryFood, Lockers = { new OtherLockerDto { Name = "1A-04", Place = "Courier Food", Since = "21 Dec 11:30", Duration = "20m" } } },
                new OtherLockerTypeDto { Type = ScreenTypes.PersonalLocker, Lockers = { new OtherLockerDto { Name = "2N-104", Place = "2-Personal-North", Since = "2 Dec 08:05", Duration = "19d 6h 25m" } } },
                new OtherLockerTypeDto { Type = ScreenTypes.CloakRoom, Lockers = { new OtherLockerDto { Name = "L-07", Place = "B-Change-Ladies", Since = "21 Dec 07:58", Duration = "6h 32m" } } }
            };
            return all.Where(o => o.Type != type).ToList();
        }
    }

    /// <summary>
    /// Bike stand flow: this stand → Unlock / Release; another stand → where it is; no locker → picker.
    /// One person at a time (session lock); our session ends only by Log out or by the countdown, not by AEOS 237.
    /// </summary>
    public sealed class BikeLocksScreen : IScreenTypeHandler
    {
        public string Key => ScreenTypes.BikeLocks;
        public string DisplayName => "Bike locks";
        public bool LockSession => true;
        public bool EndsOnAeosLogout => false;
        public bool NeedsLockerPermission => true;

        public object BuildIdleView(ScreenContext ctx) => new
        {
            free = ctx.Lockers.Count(l => l.IsFree),
            total = ctx.Lockers.Count
        };

        public static string Situation(ScreenContext ctx, ScreenSession s)
        {
            var me = s.CarrierId ?? -1;
            if (ctx.Lockers.Any(l => l.AssignedTo == me)) return "this-stand";
            if (ctx.Elsewhere.Any(l => l.AssignedTo == me)) return "other-stand";
            // No locker yet: only people whose AEOS locker template covers this stand may pick one.
            if (s.Permission == null) return "checking";
            if (!s.Permission.Allowed) return s.Permission.CheckFailed ? "check-failed" : "no-permission";
            return "picker";
        }

        public object BuildSessionView(ScreenContext ctx, ScreenSession s)
        {
            if (s.AdminMode && s.IsMaintainer)
            {
                return ScreenFormat.AdminView(ctx, s);
            }
            var me = s.CarrierId ?? -1;
            return new
            {
                // Maintainer (AEOS role) = superadmin on bike stands: offered a button into superadmin mode.
                superadmin = s.IsMaintainer,
                situation = Situation(ctx, s),
                myLockers = ScreenFormat.Mine(ctx.Lockers, s),
                elsewhere = ctx.Elsewhere.Where(l => l.AssignedTo == me)
                    .Select(l => new { name = l.Name, stand = l.StandName }).ToList(),
                picker = ctx.Lockers.Select(l => new { name = l.Name, available = l.IsFree }).ToList(),
                free = ctx.Lockers.Count(l => l.IsFree),
                total = ctx.Lockers.Count
            };
        }

        public IReadOnlyList<ScreenPreview> Previews => new List<ScreenPreview>
        {
            P("idle", "Idle: waiting for a login", null, null),
            P("superadmin-button", "Maintainer logged in: Superadmin mode button", ScreenFormat.FakeSession("Eva", 55, maintainer: true), null, me: 55),
            P("superadmin-list", "Superadmin: all locks with their users", Admin(null), null),
            P("superadmin-selected", "Superadmin: lock picked → Unlock / Release", Admin("A-04"), null),
            P("superadmin-confirm-unlock", "Superadmin: unlock confirmation", Admin("A-04", new PendingConfirm { Kind = "admin-unlock", Locker = "A-04", Title = "Unlock A-04?", Text = AdminUnlockText("A-04", "Petra Fiction"), ConfirmLabel = "Unlock" }), null),
            P("superadmin-confirm-release", "Superadmin: release confirmation", Admin("A-04", new PendingConfirm { Kind = "admin-release", Locker = "A-04", Title = "Release A-04?", Text = AdminReleaseText("A-04", "Petra Fiction"), ConfirmLabel = "Release" }), null),
            P("superadmin-done", "Superadmin: released, still in superadmin mode", Admin("A-04", r: new ActionResult { Kind = "released", Locker = "A-04", Success = true, DryRun = true }), null, freeA04: true),
            P("this-stand", "Has a locker at this stand", ScreenFormat.FakeSession("Alex", 77), "A-03"),
            P("confirm-release", "Release: confirmation", With(ScreenFormat.FakeSession("Alex", 77), p: new PendingConfirm { Kind = "release", Locker = "A-03" }), "A-03"),
            P("unlocked", "Unlocked → countdown → log out", With(ScreenFormat.FakeSession("Alex", 77), r: new ActionResult { Kind = "unlocked", Locker = "A-03", Success = true }), "A-03"),
            P("released", "Released → countdown → log out", With(ScreenFormat.FakeSession("Alex", 77), r: new ActionResult { Kind = "released", Locker = "A-03", Success = true }), null),
            P("other-stand", "Has a locker at another stand", ScreenFormat.FakeSession("Maria", 88), null),
            P("checking", "No locker: checking permission", Perm(ScreenFormat.FakeSession("Sam", 99, method: "face"), null), null),
            P("picker", "No locker, has permission: pick a free one", ScreenFormat.FakeSession("Sam", 99, method: "face"), null),
            P("confirm-take", "Picker: confirmation", With(ScreenFormat.FakeSession("Sam", 99), p: new PendingConfirm { Kind = "take", Locker = "A-05" }), null),
            P("taken", "Assigned + unlocked → countdown → log out", With(ScreenFormat.FakeSession("Sam", 99), r: new ActionResult { Kind = "taken", Locker = "A-05", Success = true }), "A-05", me: 99),
            P("taken-not-unlocked", "Assigned but unlock failed", With(ScreenFormat.FakeSession("Sam", 99), r: new ActionResult { Kind = "error", Locker = "A-05", Success = false, Message = "Locker A-05 is now assigned to you, but it could not be unlocked. Log in again and tap Unlock, or contact the reception." }), "A-05", me: 99),
            P("picker-full", "No locker: all taken", ScreenFormat.FakeSession("Sam", 99), null, allTaken: true),
            P("no-permission", "No locker, no permission for bike locks", Perm(ScreenFormat.FakeSession("Kim", 66), LockerPermission.Denied), null),
            P("error", "Action failed → countdown → log out", With(ScreenFormat.FakeSession("Alex", 77), r: new ActionResult { Kind = "error", Locker = "A-03", Success = false, Message = "Could not unlock A-03." }), "A-03"),
        };

        public static string AdminUnlockText(string locker, string? holder) => holder == null
            ? $"The door of {locker} opens now. The locker is free; nobody's assignment changes."
            : $"The door of {locker} opens now. It stays assigned to {holder}; nothing else changes.";

        public static string AdminReleaseText(string locker, string? holder) => holder == null
            ? $"{locker} is already free."
            : $"{locker} will no longer be assigned to {holder} and becomes free for anyone. The door does not open. Make sure the locker is empty.";

        private static ScreenSession Admin(string? selected, PendingConfirm? p = null, ActionResult? r = null)
        {
            var s = ScreenFormat.FakeSession("Eva", 55, maintainer: true, remainingMs: 45000);
            s.AdminMode = true;
            s.AdminSelected = selected;
            s.Pending = p;
            s.AdminResult = r;
            return s;
        }

        private static readonly string[] FakeNames = { "", "Jana Example", "Tomas Sample", "", "Petra Fiction", "", "", "Martin Demo", "" };

        private static ScreenSession Perm(ScreenSession s, LockerPermission? p)
        {
            s.Permission = p;
            return s;
        }

        private static ScreenSession With(ScreenSession s, PendingConfirm? p = null, ActionResult? r = null)
        {
            s.Pending = p;
            s.Result = r;
            return s;
        }

        private ScreenPreview P(string key, string title, ScreenSession? s, string? mine, long me = 77, bool allTaken = false, bool freeA04 = false) => new ScreenPreview
        {
            Key = key,
            Title = title,
            Build = () =>
            {
                var lockers = ScreenFormat.FakeLockers("A-", 8, allTaken ? 8 : 0, me: me, mine: mine, mineFor: new TimeSpan(2, 3, 41, 0));
                if (!allTaken)
                {
                    // A01, A02, A04, A07 used by others; the rest free (except "mine").
                    var used = freeA04 ? new[] { 1, 2, 7 } : new[] { 1, 2, 4, 7 };
                    lockers = lockers.Select(l => used.Contains((int)l.Id) && l.Name != mine
                        ? new LockerView { Id = l.Id, Name = l.Name, Size = l.Size, AssignedTo = 1000 + l.Id, SinceLocal = DateTime.Now.AddDays(-l.Id), AssignedFor = TimeSpan.FromDays(l.Id) }
                        : l).ToList();
                }
                var elsewhere = new List<ElsewhereLocker>
                {
                    new ElsewhereLocker { Name = "B-08", AssignedTo = 88, StandName = "Bike Stand B" },
                    new ElsewhereLocker { Name = "C-02", AssignedTo = 1500, StandName = "Bike Stand C" }
                };
                return ScreenFormat.Preview(Key, "Bike Stand A", this, lockers, s, elsewhere,
                    id => id > 1000 && id - 1000 < FakeNames.Length && FakeNames[id - 1000] != "" ? FakeNames[id - 1000] : null);
            }
        };
    }


    /// <summary>
    /// Courier pickup screens (food, parcels), 2026-12-21. A recipient with lockers here → they open after PickupDelayMs and
    /// are released, then the countdown logs them out. No locker → "no courier … locker assigned". Maintainer →
    /// Maintenance mode: every locker with its holder; assigned → Unlock / Release, free → Unlock / Assign
    /// (on-screen keyboard search over the registered AEOS people).
    /// </summary>
    public abstract class CourierPickupScreen : IScreenTypeHandler
    {
        public abstract string Key { get; }
        public abstract string DisplayName { get; }
        /// <summary>What is delivered, for texts: "food" | "parcel".</summary>
        protected abstract string Noun { get; }
        protected abstract string Title { get; }
        // One person at a time (the pickup runs on its own); the session ends by Log out or the countdown.
        public bool LockSession => true;
        public bool EndsOnAeosLogout => false;
        public bool AutoPickup => true;
        /// <summary>Parcels: with more than one locker, a list to unlock one by one.</summary>
        public virtual bool PickOneByOne => false;

        public object BuildIdleView(ScreenContext ctx) => new
        {
            free = ctx.Lockers.Count(l => l.IsFree),
            total = ctx.Lockers.Count,
            sizes = ScreenFormat.BySize(ctx.Lockers)
        };

        public object BuildSessionView(ScreenContext ctx, ScreenSession s)
        {
            if (s.AdminMode && s.IsMaintainer)
            {
                return ScreenFormat.AdminView(ctx, s);
            }
            if (s.PickupList != null)
            {
                return new
                {
                    situation = "pick-list",
                    lockers = s.PickupList.Select(l => new { name = l.Name, size = l.Size, since = l.Since, duration = l.Duration, opened = s.PickupOpened.Contains(l.Name) }).ToList(),
                    note = s.PickupNote,
                    superadmin = false,
                    free = ctx.Lockers.Count(l => l.IsFree),
                    total = ctx.Lockers.Count,
                    sizes = ScreenFormat.BySize(ctx.Lockers)
                };
            }
            var pickup = s.PickupLockers != null && s.PickupLockers.Count > 0;
            return new
            {
                situation = pickup ? "pickup" : "nothing",
                lockers = s.PickupLockers ?? new List<string>(),
                // Maintainer: offered Maintenance mode (not while their own pickup runs).
                superadmin = s.IsMaintainer && !pickup,
                free = ctx.Lockers.Count(l => l.IsFree),
                total = ctx.Lockers.Count,
                sizes = ScreenFormat.BySize(ctx.Lockers)
            };
        }

        public string AssignText(string locker, string person) =>
            $"{locker} will be assigned to {person}. The door does not open yet: tap Unlock next to put the {Noun} in.";

        // ---------- previews (fake people only) ----------

        /// <summary>Fake lockers of this screen: names, sizes; a few used.</summary>
        protected abstract List<LockerView> FakeLockerSet(HashSet<int> used);
        protected abstract HashSet<int> FakeUsed { get; }
        protected abstract string SampleLocker { get; }
        protected abstract string FreeLocker { get; }
        protected abstract string HeldLocker { get; }
        protected abstract int FreeLockerIndex { get; }

        protected ScreenPreview Extra(string key, string title, ScreenSession s) => P(key, title, s);

        public virtual IReadOnlyList<ScreenPreview> Previews => new List<ScreenPreview>
        {
            P("idle", "Idle: waiting for a login", null),
            P("pickup", "Has a locker: opens in 3 s", Pickup(ScreenFormat.FakeSession("Alex", 77), 3000)),
            P("picked-up", "Opened + released → countdown → log out", Pickup(ScreenFormat.FakeSession("Alex", 77), 0, new ActionResult { Kind = "picked-up", Locker = SampleLocker, Success = true, DryRun = true })),
            P("pickup-error", "Could not open → countdown → log out", Pickup(ScreenFormat.FakeSession("Alex", 77), 0, new ActionResult { Kind = "error", Locker = SampleLocker, Success = false, Message = $"Could not open {SampleLocker}. Please contact the reception." })),
            P("nothing", $"No courier {Noun} locker assigned", ScreenFormat.FakeSession("Maria", 78)),
            P("maintainer", "Maintainer: Maintenance mode button", ScreenFormat.FakeSession("Sam", 79, maintainer: true)),
            P("maintenance-list", "Maintenance: all lockers with their users", Admin(null)),
            P("maintenance-assigned", "Maintenance: assigned locker → Unlock / Release", Admin(HeldLocker)),
            P("maintenance-free", "Maintenance: free locker → Unlock / Assign", Admin(FreeLocker)),
            P("maintenance-confirm-assign", "Maintenance: assign confirmation", Admin(FreeLocker, new PendingConfirm { Kind = "admin-assign", Locker = FreeLocker, CarrierId = 1, Title = $"Assign {FreeLocker}?", Text = AssignText(FreeLocker, "Petra Fiction"), ConfirmLabel = "Assign" })),
            P("maintenance-assigned-done", $"Maintenance: assigned → Unlock to put the {Noun} in", Admin(FreeLocker, r: new ActionResult { Kind = "assigned", Locker = FreeLocker, Success = true, DryRun = true }), assignFree: true),
        };

        private ScreenSession Pickup(ScreenSession s, int inMs, ActionResult? r = null)
        {
            s.PickupLockers = new List<string> { SampleLocker };
            s.PickupAtUtc = DateTime.UtcNow.AddMilliseconds(inMs);
            s.Result = r;
            return s;
        }

        private static ScreenSession Admin(string? selected, PendingConfirm? p = null, ActionResult? r = null)
        {
            var s = ScreenFormat.FakeSession("Sam", 79, maintainer: true, remainingMs: 45000);
            s.AdminMode = true;
            s.AdminSelected = selected;
            s.Pending = p;
            s.AdminResult = r;
            return s;
        }

        private static readonly string[] FakeNames = { "Jana Example", "Tomas Sample", "Petra Fiction", "Martin Demo", "Ondrej Placeholder", "Lucia Mock", "Peter Sample", "Eva Dummy" };

        private ScreenPreview P(string key, string title, ScreenSession? s, bool assignFree = false) => new ScreenPreview
        {
            Key = key,
            Title = title,
            Build = () =>
            {
                var used = new HashSet<int>(FakeUsed);
                if (assignFree) used.Add(FreeLockerIndex);
                var lockers = FakeLockerSet(used);
                string? NameOf(long id)
                {
                    var i = (int)(id - 1000);
                    if (i == FreeLockerIndex) return "Petra Fiction";
                    return i >= 0 ? FakeNames[i % FakeNames.Length] : null;
                }
                return ScreenFormat.Preview(Key, Title, this, lockers, s, nameOf: NameOf);
            }
        };

        /// <summary>Fake locker for previews: assigned to fake carrier 1000+i when used.</summary>
        protected static LockerView Fake(int i, string name, string size, bool used)
        {
            var span = TimeSpan.FromMinutes(i * 7 + 5);
            return new LockerView
            {
                Id = i, Name = name, Size = size,
                AssignedTo = used ? 1000 + i : 0,
                SinceLocal = used ? DateTime.Now - span : null,
                AssignedFor = used ? span : null
            };
        }
    }

    /// <summary>Courier food: 27 lockers F-101..F-309.</summary>
    public sealed class CourierDeliveryFoodScreen : CourierPickupScreen
    {
        public override string Key => ScreenTypes.CourierDeliveryFood;
        public override string DisplayName => "Courier delivery: food";
        protected override string Noun => "food";
        protected override string Title => "Courier Food";
        protected override HashSet<int> FakeUsed => new HashSet<int> { 2, 4, 7, 12, 20 };
        protected override string SampleLocker => "F-104";
        protected override string FreeLocker => "F-105";
        protected override string HeldLocker => "F-102";
        protected override int FreeLockerIndex => 5;
        protected override List<LockerView> FakeLockerSet(HashSet<int> used) =>
            Enumerable.Range(1, 27).Select(i => Fake(i, $"F-{(i - 1) / 9 + 1}{(i - 1) % 9 + 1:00}", "M", used.Contains(i))).ToList();
    }

    /// <summary>Courier items (parcels / mail): 48 lockers M-101..M-412 in sizes S / M / XL.</summary>
    public sealed class CourierDeliveryMailScreen : CourierPickupScreen
    {
        public override string Key => ScreenTypes.CourierDeliveryMail;
        public override string DisplayName => "Courier delivery: items";
        protected override string Noun => "parcel";
        protected override string Title => "Courier Items";
        public override bool PickOneByOne => true;

        public override IReadOnlyList<ScreenPreview> Previews => base.Previews.Concat(new[]
        {
            Extra("pick-list", "More than one parcel: unlock one by one", List(null)),
            Extra("pick-list-one-open", "More than one parcel: one opened", List("M-210", new ActionResult { Kind = "picked-up", Locker = "M-210", Success = true, DryRun = true })),
            Extra("pick-list-error", "More than one parcel: unlock failed", List(null, new ActionResult { Kind = "error", Locker = "M-104", Success = false, Message = "Could not open M-104. Please try again or contact the reception." })),
        }).ToList();

        private static ScreenSession List(string? opened, ActionResult? note = null)
        {
            var s = ScreenFormat.FakeSession("Alex", 77);
            s.PickupList = new List<MyLockerDto>
            {
                new MyLockerDto { Name = "M-104", Size = "S", Since = "21 Dec 09:12", Duration = "5h 58m" },
                new MyLockerDto { Name = "M-210", Size = "M", Since = "20 Dec 16:40", Duration = "22h 30m" },
                new MyLockerDto { Name = "M-403", Size = "XL", Since = "18 Dec 11:05", Duration = "3d 4h 5m" }
            };
            if (opened != null) s.PickupOpened.Add(opened);
            s.PickupNote = note;
            return s;
        }
        protected override HashSet<int> FakeUsed => new HashSet<int> { 2, 4, 9, 13, 20, 26, 31, 40, 45 };
        protected override string SampleLocker => "M-104";
        protected override string FreeLocker => "M-105";
        protected override string HeldLocker => "M-102";
        protected override int FreeLockerIndex => 5;
        protected override List<LockerView> FakeLockerSet(HashSet<int> used) =>
            Enumerable.Range(1, 48).Select(i => Fake(i, $"M-{(i - 1) / 12 + 1}{(i - 1) % 12 + 1:00}", i <= 18 ? "S" : i <= 42 ? "M" : "XL", used.Contains(i))).ToList();
    }

    /// <summary>
    /// Cloak room (change room) lockers, 2026-12-21. One locker per person: a person with a locker here → Unlock, or
    /// Release (confirmed); after the result the countdown logs them out. No locker here → a short message.
    /// Maintainer → Maintenance mode: every locker with its holder, Unlock / Release (confirmed). No picker, no assign.
    /// </summary>
    public sealed class CloakRoomScreen : IScreenTypeHandler
    {
        public string Key => ScreenTypes.CloakRoom;
        public string DisplayName => "Cloak room";
        public bool LockSession => true;
        public bool EndsOnAeosLogout => false;
        // "Claim a locker" only for people whose AEOS locker template covers this cloak room (read-only check at login).
        public bool NeedsLockerPermission => true;

        /// <summary>this-room | checking | no-permission | check-failed | claim (allowed, free lockers) | full (allowed, none free)</summary>
        public static string Situation(ScreenContext ctx, ScreenSession s)
        {
            var me = s.CarrierId ?? -1;
            if (ctx.Lockers.Any(l => l.AssignedTo == me)) return "this-room";
            if (s.Permission == null) return "checking";
            if (!s.Permission.Allowed) return s.Permission.CheckFailed ? "check-failed" : "no-permission";
            if (!ctx.Lockers.Any(l => l.IsFree)) return "full";
            return s.ClaimPicking ? "claim-pick" : "claim";
        }

        public object BuildIdleView(ScreenContext ctx) => new
        {
            free = ctx.Lockers.Count(l => l.IsFree),
            total = ctx.Lockers.Count
        };

        public object BuildSessionView(ScreenContext ctx, ScreenSession s)
        {
            if (s.AdminMode && s.IsMaintainer)
            {
                return ScreenFormat.AdminView(ctx, s);
            }
            var mine = ScreenFormat.Mine(ctx.Lockers, s);
            return new
            {
                superadmin = s.IsMaintainer,
                situation = Situation(ctx, s),
                myLockers = mine,
                // Claim a locker: the free ones to pick from.
                freeLockers = ctx.Lockers.Where(l => l.IsFree).Select(l => l.Name).ToList(),
                free = ctx.Lockers.Count(l => l.IsFree),
                total = ctx.Lockers.Count
            };
        }

        public static string ClaimText(string locker) => $"{locker} will be assigned to you and unlocked right away.";

        public static string ReleaseText(string locker) =>
            $"{locker} will no longer be yours and becomes free for others. Please make sure it is empty.";

        public IReadOnlyList<ScreenPreview> Previews => new List<ScreenPreview>
        {
            P("idle", "Idle: waiting for a login", null, null),
            P("this-room", "Has a locker here: Unlock / Release", ScreenFormat.FakeSession("Alex", 77), "L-07"),
            P("confirm-release", "Release: confirmation", With(ScreenFormat.FakeSession("Alex", 77), p: new PendingConfirm { Kind = "release", Locker = "L-07", Title = "Release L-07?", Text = ReleaseText("L-07"), ConfirmLabel = "Release" }), "L-07"),
            P("unlocked", "Unlocked → countdown → log out", With(ScreenFormat.FakeSession("Alex", 77), r: new ActionResult { Kind = "unlocked", Locker = "L-07", Success = true, DryRun = true }), "L-07"),
            P("released", "Released → countdown → log out", With(ScreenFormat.FakeSession("Alex", 77), r: new ActionResult { Kind = "released", Locker = "L-07", Success = true, DryRun = true }), null),
            P("error", "Action failed → countdown → log out", With(ScreenFormat.FakeSession("Alex", 77), r: new ActionResult { Kind = "error", Locker = "L-07", Success = false, Message = "Could not unlock L-07. Please contact the reception." }), "L-07"),
            P("claim", "No locker, allowed: Claim a locker", ScreenFormat.FakeSession("Maria", 78), null),
            P("claim-pick", "Claim: pick one of the free lockers", Picking(ScreenFormat.FakeSession("Maria", 78)), null),
            P("confirm-claim", "Claim: confirmation", With(Picking(ScreenFormat.FakeSession("Maria", 78)), p: new PendingConfirm { Kind = "claim", Locker = "L-05", Title = "Claim L-05?", Text = ClaimText("L-05"), ConfirmLabel = "Claim" }), null),
            P("claimed", "Claimed: assigned + unlocked → countdown → log out", With(ScreenFormat.FakeSession("Maria", 78), r: new ActionResult { Kind = "claimed", Locker = "L-02", Success = true, DryRun = true }), "L-02", me: 78),
            P("checking", "No locker: checking permission", Perm(ScreenFormat.FakeSession("Maria", 78), null), null),
            P("no-permission", "No locker, no permission for this cloak room", Perm(ScreenFormat.FakeSession("Kim", 66), LockerPermission.Denied), null),
            P("full", "No locker, allowed, all taken", ScreenFormat.FakeSession("Maria", 78), null, allTaken: true),
            P("maintainer", "Maintainer: Maintenance mode button", ScreenFormat.FakeSession("Sam", 79, maintainer: true), null),
            P("maintenance-list", "Maintenance: all lockers with their users", Admin(null), null),
            P("maintenance-selected", "Maintenance: locker picked → Unlock / Release", Admin("L-04"), null),
            P("maintenance-confirm-release", "Maintenance: release confirmation", Admin("L-04", new PendingConfirm { Kind = "admin-release", Locker = "L-04", Title = "Release L-04?", Text = BikeLocksScreen.AdminReleaseText("L-04", "Petra Fiction"), ConfirmLabel = "Release" }), null),
        };

        private static ScreenSession With(ScreenSession s, PendingConfirm? p = null, ActionResult? r = null)
        {
            s.Pending = p;
            s.Result = r;
            return s;
        }

        private static ScreenSession Perm(ScreenSession s, LockerPermission? p)
        {
            s.Permission = p;
            return s;
        }

        private static ScreenSession Picking(ScreenSession s)
        {
            s.ClaimPicking = true;
            return s;
        }

        private static ScreenSession Admin(string? selected, PendingConfirm? p = null)
        {
            var s = ScreenFormat.FakeSession("Sam", 79, maintainer: true, remainingMs: 45000);
            s.AdminMode = true;
            s.AdminSelected = selected;
            s.Pending = p;
            return s;
        }

        private static readonly string[] FakeNames = { "Jana Example", "Tomas Sample", "Petra Fiction", "Martin Demo", "Lucia Mock", "Eva Dummy" };

        private ScreenPreview P(string key, string title, ScreenSession? s, string? mine, long me = 77, bool allTaken = false) => new ScreenPreview
        {
            Key = key,
            Title = title,
            Build = () =>
            {
                var used = allTaken ? Enumerable.Range(1, 22).ToHashSet() : new HashSet<int> { 1, 4, 6, 9, 13, 17, 20 };
                var lockers = Enumerable.Range(1, 22).Select(i =>
                {
                    var name = $"L-{i:00}";
                    var isMine = mine != null && name == mine;
                    var isUsed = isMine || (used.Contains(i) && name != mine);
                    var span = isMine ? new TimeSpan(0, 3, 12, 0) : TimeSpan.FromMinutes(i * 23 + 10);
                    return new LockerView
                    {
                        Id = i, Name = name, Size = "M",
                        AssignedTo = isMine ? s?.CarrierId ?? me : isUsed ? 1000 + i : 0,
                        SinceLocal = isUsed ? DateTime.Now - span : null,
                        AssignedFor = isUsed ? span : null
                    };
                }).ToList();
                string? NameOf(long id)
                {
                    var i = (int)(id - 1000);
                    if (i == 4) return "Petra Fiction";
                    return i >= 0 ? FakeNames[i % FakeNames.Length] : null;
                }
                return ScreenFormat.Preview(Key, "Cloak Room Ladies", this, lockers, s, nameOf: NameOf);
            }
        };
    }

    /// <summary>
    /// Personal lockers (All Personal) and shared lockers (Sales Team Lockers), 2026-12-22. One screen per floor side
    /// (6 AEpus). The person sees their lockers at this controller: one → Unlock; several → pick which one to unlock.
    /// Shared lockers count as theirs when their AEOS locker template covers the shared group (read-only check at
    /// login). Their personal lockers on other floors are listed too. Maintainer → Maintenance mode: Unlock / Release
    /// (confirmed) for every locker; shared lockers have no holder, so only Unlock.
    /// </summary>
    public sealed class PersonalLockerScreen : IScreenTypeHandler
    {
        public string Key => ScreenTypes.PersonalLocker;
        public string DisplayName => "Personal lockers";
        public bool LockSession => true;
        public bool EndsOnAeosLogout => false;
        // One read-only profile lookup at login: may they claim a personal locker (non-shared groups, also gives the
        // network/preset for the assignment), and may they use the shared lockers here.
        public bool NeedsLockerPermission => true;
        public IEnumerable<long> PermissionGroupIds(ResolvedController c) => c.LockerGroupIds.Where(id => !c.SharedGroupIds.Contains(id));
        public IEnumerable<long> SharedPermissionGroupIds(ResolvedController c) => c.SharedGroupIds;

        /// <summary>
        /// Claim a personal locker here: has-one | checking | no-permission | check-failed | limit (template maximum
        /// reached with lockers on other floors) | full | claim | claim-pick.
        /// </summary>
        public static string ClaimSituation(ScreenContext ctx, ScreenSession s)
        {
            var me = s.CarrierId ?? -1;
            if (ctx.Lockers.Any(l => !l.Shared && l.AssignedTo == me)) return "has-one";
            if (s.Permission == null) return "checking";
            if (!s.Permission.Allowed) return s.Permission.CheckFailed ? "check-failed" : "no-permission";
            var held = ctx.Elsewhere.Count(e => e.AssignedTo == me);
            if (s.Permission.MaximumLockers is int max && max > 0 && held >= max) return "limit";
            if (!ctx.Lockers.Any(l => l.IsFree && !l.Shared)) return "full";
            return s.ClaimPicking ? "claim-pick" : "claim";
        }

        public object BuildIdleView(ScreenContext ctx) => new
        {
            free = ctx.Lockers.Count(l => l.IsFree && !l.Shared),
            total = ctx.Lockers.Count
        };

        /// <summary>Lockers at this controller the person may unlock: their own + shared ones their template covers.</summary>
        public static List<LockerView> Usable(ScreenContext ctx, ScreenSession s)
        {
            var me = s.CarrierId ?? -1;
            var sharedOk = s.SharedPermission?.Allowed == true;
            return ctx.Lockers
                .Where(l => l.Shared ? sharedOk : l.AssignedTo == me)
                .OrderBy(l => l.Shared)
                .ThenBy(l => l.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public object BuildSessionView(ScreenContext ctx, ScreenSession s)
        {
            if (s.AdminMode && s.IsMaintainer)
            {
                return ScreenFormat.AdminView(ctx, s);
            }
            var me = s.CarrierId ?? -1;
            var usable = Usable(ctx, s);
            var claim = ClaimSituation(ctx, s);
            // claim-pick (the free-locker list) wins; then their lockers here; then why there is nothing to unlock.
            var situation = claim == "claim-pick" ? "claim-pick"
                : usable.Count > 0 ? "mine"
                : claim switch { "claim" or "full" or "limit" or "checking" or "check-failed" => claim, _ => "none" };
            return new
            {
                superadmin = s.IsMaintainer,
                situation,
                // A shared locker only: they may still claim a personal one.
                canClaim = claim == "claim",
                freeLockers = ctx.Lockers.Where(l => l.IsFree && !l.Shared).Select(l => l.Name).ToList(),
                lockers = usable.Select(l =>
                {
                    var m = ScreenFormat.ToMyLocker(l);
                    return new { name = l.Name, shared = l.Shared, group = l.Group, since = l.Shared ? null : m.Since, duration = l.Shared ? null : m.Duration };
                }).ToList(),
                // Their personal lockers on the other floors.
                elsewhere = ctx.Elsewhere.Where(e => e.AssignedTo == me).Select(e => new { name = e.Name, place = e.StandName }).ToList(),
                free = ctx.Lockers.Count(l => l.IsFree && !l.Shared),
                total = ctx.Lockers.Count
            };
        }

        public IReadOnlyList<ScreenPreview> Previews => new List<ScreenPreview>
        {
            P("idle", "Idle: waiting for a login", null),
            P("one", "One locker here: Unlock", ScreenFormat.FakeSession("Alex", 77), mine: new[] { "3N-104" }),
            P("several", "Several lockers here (one shared): pick which to unlock", ScreenFormat.FakeSession("Alex", 77), mine: new[] { "3N-104", "3N-207" }, shared: true),
            P("several-elsewhere", "One here + one on another floor", ScreenFormat.FakeSession("Alex", 77), mine: new[] { "3N-104" }, elsewhere: true),
            P("unlocked", "Unlocked → countdown → log out", With(ScreenFormat.FakeSession("Alex", 77), r: new ActionResult { Kind = "unlocked", Locker = "3N-207", Success = true, DryRun = true }), mine: new[] { "3N-104", "3N-207" }),
            P("error", "Unlock failed → countdown → log out", With(ScreenFormat.FakeSession("Alex", 77), r: new ActionResult { Kind = "error", Locker = "3N-104", Success = false, Message = "Could not unlock 3N-104. Please contact the reception." }), mine: new[] { "3N-104" }),
            P("none-elsewhere", "No locker here, one on another floor", ScreenFormat.FakeSession("Maria", 78), elsewhere: true),
            P("claim", "No locker here, allowed: Claim a locker", ScreenFormat.FakeSession("Maria", 78)),
            P("claim-pick", "Claim: pick one of the free lockers", Picking(ScreenFormat.FakeSession("Maria", 78))),
            P("confirm-claim", "Claim: confirmation", With(Picking(ScreenFormat.FakeSession("Maria", 78)), p: new PendingConfirm { Kind = "claim", Locker = "3N-103", Title = "Claim 3N-103?", Text = CloakRoomScreen.ClaimText("3N-103"), ConfirmLabel = "Claim" })),
            P("claimed", "Claimed: assigned + unlocked → countdown → log out", With(ScreenFormat.FakeSession("Maria", 78), r: new ActionResult { Kind = "claimed", Locker = "3N-103", Success = true, DryRun = true }), mine: new[] { "3N-103" }),
            P("shared-and-claim", "Only a shared locker here: Unlock it, or claim a personal one", ScreenFormat.FakeSession("Alex", 77), shared: true),
            P("none", "No locker here, not allowed to claim", Perm(ScreenFormat.FakeSession("Maria", 78), LockerPermission.Denied)),
            P("maintainer", "Maintainer: Maintenance mode button", ScreenFormat.FakeSession("Sam", 79, maintainer: true)),
            P("maintenance-list", "Maintenance: all lockers with their users", Admin(null), shared: true),
            P("maintenance-selected", "Maintenance: locker picked → Unlock / Release", Admin("3N-106"), shared: true),
            P("maintenance-shared", "Maintenance: shared locker picked → Unlock only", Admin("3N-101"), shared: true),
            P("maintenance-confirm-release", "Maintenance: release confirmation", Admin("3N-106", new PendingConfirm { Kind = "admin-release", Locker = "3N-106", Title = "Release 3N-106?", Text = BikeLocksScreen.AdminReleaseText("3N-106", "Petra Fiction"), ConfirmLabel = "Release" }), shared: true),
        };

        private static ScreenSession With(ScreenSession s, PendingConfirm? p = null, ActionResult? r = null)
        {
            s.Pending = p;
            s.Result = r;
            return s;
        }

        private static ScreenSession Admin(string? selected, PendingConfirm? p = null)
        {
            var s = ScreenFormat.FakeSession("Sam", 79, maintainer: true, remainingMs: 45000);
            s.AdminMode = true;
            s.AdminSelected = selected;
            s.Pending = p;
            return s;
        }

        private static ScreenSession Perm(ScreenSession s, LockerPermission p)
        {
            s.Permission = p;
            return s;
        }

        private static ScreenSession Picking(ScreenSession s)
        {
            s.ClaimPicking = true;
            return s;
        }

        private static readonly string[] FakeNames = { "Jana Example", "Tomas Sample", "Petra Fiction", "Martin Demo", "Lucia Mock", "Eva Dummy" };

        private ScreenPreview P(string key, string title, ScreenSession? s, string[]? mine = null, bool shared = false, bool elsewhere = false) => new ScreenPreview
        {
            Key = key,
            Title = title,
            Build = () =>
            {
                // 3N-101 … 3N-108, 3N-201 … 3N-208, … : 32 lockers, as on a real floor side.
                var names = Enumerable.Range(1, 4).SelectMany(r => Enumerable.Range(1, 8).Select(i => $"3N-{r}{i:00}")).ToList();
                var me = s?.CarrierId ?? 77;
                var lockers = names.Select((name, i) =>
                {
                    var isShared = shared && name == "3N-101";
                    var isMine = mine != null && mine.Contains(name);
                    var isUsed = !isShared && (isMine || i % 3 != 2);
                    var span = isMine ? TimeSpan.FromDays(84 + i) : TimeSpan.FromDays(i * 9 + 3).Add(TimeSpan.FromHours(i));
                    return new LockerView
                    {
                        Id = i + 1, Name = name, Size = "M",
                        Group = isShared ? "Sales Team Lockers" : "All Personal",
                        Shared = isShared,
                        AssignedTo = isMine ? me : isUsed ? 1000 + i : 0,
                        SinceLocal = isUsed ? DateTime.Now - span : null,
                        AssignedFor = isUsed ? span : null
                    };
                }).ToList();
                var away = elsewhere
                    ? new List<ElsewhereLocker> { new ElsewhereLocker { Name = "1S-212", AssignedTo = me, StandName = "Personal Lockers 1 South" } }
                    : null;
                string? NameOf(long id)
                {
                    var i = (int)(id - 1000);
                    if (i == 5) return "Petra Fiction";
                    return i >= 0 ? FakeNames[i % FakeNames.Length] : null;
                }
                // Previews: shared access = the fake session's permission (FakeSession allows).
                if (s != null && shared) s.SharedPermission = s.Permission;
                return ScreenFormat.Preview(Key, "Personal Lockers 3 North", this, lockers, s, away, NameOf);
            }
        };
    }
}
