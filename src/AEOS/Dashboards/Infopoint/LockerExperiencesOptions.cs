using System;
using System.Collections.Generic;

namespace Innovatrics.SmartFace.Integrations.AeosDashboards.Infopoint
{
    /// <summary>
    /// Bound from <c>AeosDashboards:LockerExperiences</c>. Configuration lives in appsettings.json only.
    /// </summary>
    public class LockerExperiencesOptions
    {
        public const string SectionName = "AeosDashboards:LockerExperiences";

        public bool Enabled { get; set; } = false;

        /// <summary>Incremental AEOS event poll interval (one watcher for all controllers).</summary>
        public int EventPollingPeriodMs { get; set; } = 1000;

        /// <summary>
        /// Time zone the AEOS server writes event times in (events are local time, not UTC).
        /// IANA id, e.g. Europe/Bratislava. Empty = the time zone of this machine.
        /// </summary>
        public string? AeosTimeZone { get; set; } = "Europe/Bratislava";

        /// <summary>How long a screen session lasts after a login (same as the native AEOS infopoint session).</summary>
        public int ScreenTimeoutMs { get; set; } = 10000;

        /// <summary>Courier food pickup: how long after login the person's food lockers open (and are released).</summary>
        public int PickupDelayMs { get; set; } = 3000;

        /// <summary>Countdown while in superadmin mode (restarts on every tap).</summary>
        public int AdminScreenTimeoutMs { get; set; } = 60000;

        /// <summary>
        /// How long the "your other lockers" detail popup stays open before it closes by itself (the person's lockers of
        /// other screen types, shown as icons after login; tapping one opens the popup).
        /// </summary>
        public int OtherLockersPopupMs { get; set; } = 5000;

        /// <summary>How long the screen keeps showing the result after AEOS reports the infopoint logout.</summary>
        public int LogoutLingerMs { get; set; } = 3000;

        /// <summary>How far back to look for 122 LockerOccupied events at startup ("assigned since").</summary>
        public int AssignmentLookbackDays { get; set; } = 30;

        /// <summary>Upper bound of events read by the startup look-back scan.</summary>
        public int AssignmentLookbackMaxEvents { get; set; } = 20000;

        /// <summary>
        /// Design / flow testing. Shows a small Test button on every screen (test logins that behave like a real 238 login),
        /// and simulates every action (unlock / release / assign) in an in-memory overlay. NEVER writes to AEOS, even with
        /// AllowChanges=true. Default false; enable in appsettings.local.json only, never in production.
        /// </summary>
        public bool DryRun { get; set; } = false;

        /// <summary>
        /// Extra guard for REAL writes (DryRun=false and AeosDashboards:AllowChanges=true): only these locker names may be
        /// unlocked / released / assigned from an infopoint. Empty (default) = no real writes at all. "*" = every locker.
        /// </summary>
        public List<string> RealWriteLockers { get; set; } = new List<string>();

        public List<InfopointControllerOptions> Controllers { get; set; } = new List<InfopointControllerOptions>();

        /// <summary>
        /// Locker types without an infopoint screen that still show as a "your other lockers" icon after login
        /// (e.g. commonLocker → All Personal). Types: see <see cref="OtherLockerKinds"/>.
        /// </summary>
        public List<OtherLockerTypeOptions> OtherLockerTypes { get; set; } = new List<OtherLockerTypeOptions>();
    }

    public class OtherLockerTypeOptions
    {
        /// <summary>commonLocker</summary>
        public string Type { get; set; } = string.Empty;
        public List<string> LockerGroups { get; set; } = new List<string>();
    }

    /// <summary>"Your other lockers" types that are not screen types (no infopoint of their own).</summary>
    public static class OtherLockerKinds
    {
        public const string CommonLocker = "commonLocker";
        // cloakRoom is a screen type now (its groups have customScreen: cloakRoom), so it is no longer listed here.
        public static readonly string[] All = { CommonLocker };

        public static string? Normalize(string? key) =>
            key == null ? null : Array.Find(All, k => string.Equals(k, key.Trim(), StringComparison.OrdinalIgnoreCase));

        /// <summary>Fixed icon order in the footer: the screen types first, then these.</summary>
        public static int Order(string type)
        {
            var i = Array.IndexOf(ScreenTypes.All, type);
            if (i >= 0) return i;
            var j = Array.IndexOf(All, type);
            return j >= 0 ? ScreenTypes.All.Length + j : 99;
        }
    }

    public class InfopointControllerOptions
    {
        /// <summary>Unique, URL-safe id: the customer screen is served at /controller/{ControllerId}.</summary>
        public string ControllerId { get; set; } = string.Empty;

        /// <summary>Display name shown in the screen header.</summary>
        public string? Name { get; set; }

        /// <summary>AEpu host name as reported in EventInfo.HostName of event 238 (LockerInfoPointLoginEvent).</summary>
        public string AepuHostName { get; set; } = string.Empty;

        /// <summary>Optional: the infopoint name (IPN in the event attribute, e.g. LockerInfoPoint.1). Needed only if one AEpu has 2 infopoints.</summary>
        public string? InfopointName { get; set; }

        /// <summary>AEOS locker groups behind this screen. The screen type comes from their customScreen.</summary>
        public List<string> LockerGroups { get; set; } = new List<string>();

        /// <summary>
        /// Optional: the screen type, for groups that have no customScreen (e.g. personalLocker for All Personal and
        /// Sales Team Lockers, which have no Locker Management layout and should not get a tab there).
        /// </summary>
        public string? ScreenType { get; set; }

        /// <summary>
        /// Optional: only lockers wired to these AEpu hosts. Default = AepuHostName (a group such as Bike Locks spans
        /// several stands; each stand shows only its own lockers). Use "*" for all lockers of the groups.
        /// </summary>
        public List<string>? LockerHostNames { get; set; }

        /// <summary>Optional override of the global ScreenTimeoutMs.</summary>
        public int? ScreenTimeoutMs { get; set; }
    }
}
