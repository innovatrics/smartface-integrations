using System;
using System.Collections.Generic;

namespace Innovatrics.SmartFace.Integrations.AeosDashboards.Infopoint
{
    /// <summary>The 3 screen types of the first version. Value = the customScreen key in appsettings.json.</summary>
    public static class ScreenTypes
    {
        public const string BikeLocks = "bikeLocks";
        public const string CourierDeliveryMail = "courierDeliveryMail";
        public const string CourierDeliveryFood = "courierDeliveryFood";
        public const string CloakRoom = "cloakRoom";
        public const string PersonalLocker = "personalLocker";

        public static readonly string[] All = { BikeLocks, CourierDeliveryMail, CourierDeliveryFood, CloakRoom, PersonalLocker };

        public static bool IsKnown(string? key) => Normalize(key) != null;

        public static string? Normalize(string? key)
        {
            if (key == null) return null;
            foreach (var t in All)
            {
                if (string.Equals(t, key.Trim(), StringComparison.OrdinalIgnoreCase)) return t;
            }
            return null;
        }
    }

    public sealed class ScreenSession
    {
        public string SessionId { get; init; } = Guid.NewGuid().ToString("N");
        public long? CarrierId { get; init; }
        public string FirstName { get; init; } = string.Empty;
        public IReadOnlyList<string> Roles { get; init; } = Array.Empty<string>();
        /// <summary>face | badge | simulated</summary>
        public string LoginMethod { get; init; } = "badge";
        public DateTime StartedUtc { get; init; }
        public DateTime ExpiresUtc { get; set; }
        public bool LoggedOut { get; set; }
        public ScreenAction? LastAction { get; set; }

        /// <summary>A confirmation the person has to answer (modal): release | take. Server-owned so it survives pushes.</summary>
        public PendingConfirm? Pending { get; set; }

        /// <summary>Outcome of an action (unlocked / released / taken / error). After a result only Log out is offered.</summary>
        public ActionResult? Result { get; set; }

        /// <summary>True while an AEOS (or dry-run) call runs: a second tap is ignored.</summary>
        public bool ActionInFlight { get; set; }

        public bool IsTest { get; init; }

        /// <summary>
        /// May this person take a locker of this controller's groups (AEOS locker template)? Null while the read-only
        /// check runs (right after login). Carries the network/preset ids used for the assignment.
        /// </summary>
        public LockerPermission? Permission { get; set; }

        /// <summary>Superadmin mode (AEOS role Maintainer): list of all locks at the stand, unlock / release any of them.</summary>
        public bool AdminMode { get; set; }
        /// <summary>Lock picked in the superadmin list (its Unlock / Release panel is shown).</summary>
        public string? AdminSelected { get; set; }
        /// <summary>Outcome of the last superadmin action. Unlike Result it does not end the session.</summary>
        public ActionResult? AdminResult { get; set; }

        /// <summary>
        /// Courier food pickup: the person's lockers at this controller, unlocked + released automatically at
        /// PickupAtUtc (a few seconds after login). Null = nothing to pick up.
        /// </summary>
        public List<string>? PickupLockers { get; set; }
        public DateTime? PickupAtUtc { get; set; }

        /// <summary>
        /// Courier parcels, more than one locker: the person's lockers (snapshot at login, with since / how long),
        /// each unlocked (+ released) by its own button. Null = not this mode.
        /// </summary>
        public List<MyLockerDto>? PickupList { get; set; }
        public HashSet<string> PickupOpened { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        /// <summary>Outcome of the last one-by-one unlock (shown above the list).</summary>
        public ActionResult? PickupNote { get; set; }

        /// <summary>Personal lockers: access to the shared lockers here (their template covers the Shared group).</summary>
        public LockerPermission? SharedPermission { get; set; }

        /// <summary>Dry-run test only: shared-locker access for this session, instead of asking AEOS.</summary>
        public LockerPermission? TestSharedPermission { get; set; }

        /// <summary>Cloak room: the person tapped Claim a locker and sees the free lockers to pick from.</summary>
        public bool ClaimPicking { get; set; }

        public bool IsMaintainer => Contains(Roles, "Maintainer");

        private static bool Contains(IReadOnlyList<string> list, string value)
        {
            foreach (var v in list)
            {
                if (string.Equals(v, value, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }

    public sealed class PendingConfirm
    {
        /// <summary>release | take | admin-unlock | admin-release | admin-assign</summary>
        public string Kind { get; init; } = string.Empty;
        public string Locker { get; init; } = string.Empty;
        /// <summary>admin-assign: the person the locker goes to.</summary>
        public long? CarrierId { get; init; }
        /// <summary>Optional server-written explanation shown in the modal (superadmin actions).</summary>
        public string? Title { get; init; }
        public string? Text { get; init; }
        public string? ConfirmLabel { get; init; }
    }

    public sealed class ActionResult
    {
        /// <summary>unlocked | released | taken | assigned | picked-up | picked-up-not-released | error</summary>
        public string Kind { get; init; } = string.Empty;
        public string Locker { get; init; } = string.Empty;
        public bool Success { get; init; }
        public string? Message { get; init; }
        public bool DryRun { get; init; }
    }

    public sealed class ScreenAction
    {
        /// <summary>opened | assigned | freed</summary>
        public string Kind { get; init; } = string.Empty;
        public string Locker { get; init; } = string.Empty;
        public DateTime AtUtc { get; init; }
    }

    /// <summary>What the customer screen renders. Serialized as camelCase JSON and pushed over SSE.</summary>
    public sealed class ScreenState
    {
        public string ControllerId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string ScreenType { get; set; } = string.Empty;
        /// <summary>idle | session | unavailable</summary>
        public string Mode { get; set; } = "idle";
        public DateTime NowUtc { get; set; } = DateTime.UtcNow;
        public ScreenSessionDto? Session { get; set; }
        public object? View { get; set; }
        public string? Message { get; set; }
        public bool Preview { get; set; }
        /// <summary>Dry run is on: show the DRY RUN badge (the Test button itself is rendered by the server).</summary>
        public bool DryRun { get; set; }
        /// <summary>Auto-close time of the "other lockers" detail popup.</summary>
        public int OtherLockersPopupMs { get; set; } = 5000;
    }

    public sealed class ScreenSessionDto
    {
        public string SessionId { get; set; } = string.Empty;
        public string FirstName { get; set; } = string.Empty;
        public bool IsMaintainer { get; set; }
        public string LoginMethod { get; set; } = string.Empty;
        public long RemainingMs { get; set; }
        public long TotalMs { get; set; }
        public bool LoggedOut { get; set; }
        public ScreenActionDto? LastAction { get; set; }
        public PendingConfirm? Pending { get; set; }
        public ActionResult? Result { get; set; }
        public bool Busy { get; set; }
        public bool AdminMode { get; set; }
        public string? AdminSelected { get; set; }
        public ActionResult? AdminResult { get; set; }
        /// <summary>Courier food pickup: lockers that open automatically, and in how many ms (0 = now / done).</summary>
        public List<string>? PickupLockers { get; set; }
        public long PickupInMs { get; set; }
        /// <summary>The person's lockers of OTHER screen types (e.g. a food delivery while at a bike stand), one entry per type.</summary>
        public List<OtherLockerTypeDto> OtherLockers { get; set; } = new List<OtherLockerTypeDto>();
    }

    /// <summary>The logged-in person's lockers of one other screen type.</summary>
    public sealed class OtherLockerTypeDto
    {
        /// <summary>bikeLocks | courierDeliveryMail | courierDeliveryFood | commonLocker | cloakRoom</summary>
        public string Type { get; set; } = string.Empty;
        public List<OtherLockerDto> Lockers { get; set; } = new List<OtherLockerDto>();
    }

    public sealed class OtherLockerDto
    {
        public string Name { get; set; } = string.Empty;
        /// <summary>Where it is: the display name of the controller serving it, else the locker group name.</summary>
        public string Place { get; set; } = string.Empty;
        public string? Since { get; set; }
        public string? Duration { get; set; }
    }

    public sealed class ScreenActionDto
    {
        public string Kind { get; set; } = string.Empty;
        public string Locker { get; set; } = string.Empty;
    }

    /// <summary>A locker as the screens see it.</summary>
    public sealed class LockerView
    {
        public long Id { get; init; }
        public string Name { get; init; } = string.Empty;
        public string Group { get; init; } = string.Empty;
        public string Size { get; init; } = "M";
        public long AssignedTo { get; init; }
        public bool IsFree => AssignedTo <= 0;
        /// <summary>A locker of a Shared group (e.g. Sales Team Lockers): nobody holds it, the AEOS template gives access.</summary>
        public bool Shared { get; init; }
        /// <summary>Assignment start in AEOS local time, if known.</summary>
        public DateTime? SinceLocal { get; init; }
        public TimeSpan? AssignedFor { get; init; }
    }

    /// <summary>A locker of the same groups that is wired to ANOTHER controller (e.g. another bike stand).</summary>
    public sealed class ElsewhereLocker
    {
        public string Name { get; init; } = string.Empty;
        public long AssignedTo { get; init; }
        /// <summary>Display name of the controller (stand) it belongs to, or null if no controller serves its AEpu.</summary>
        public string? StandName { get; init; }
    }

    /// <summary>Everything a screen type needs to build its view. Read-only snapshot.</summary>
    public sealed class ScreenContext
    {
        public string ControllerName { get; init; } = string.Empty;
        public IReadOnlyList<LockerView> Lockers { get; init; } = Array.Empty<LockerView>();
        public IReadOnlyList<ElsewhereLocker> Elsewhere { get; init; } = Array.Empty<ElsewhereLocker>();
        /// <summary>Full name of a carrier (superadmin list only).</summary>
        public Func<long, string?> NameOf { get; init; } = _ => null;
    }

    public sealed class MyLockerDto
    {
        public string Name { get; set; } = string.Empty;
        public string Size { get; set; } = string.Empty;
        public string? Since { get; set; }
        public string? Duration { get; set; }
    }

    public sealed class SizeCountDto
    {
        public string Size { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public int Free { get; set; }
        public int Total { get; set; }
    }
}
