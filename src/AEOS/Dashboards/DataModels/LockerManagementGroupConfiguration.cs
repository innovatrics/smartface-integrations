using System.Collections.Generic;

namespace Innovatrics.SmartFace.Integrations.AeosDashboards
{
    public class LockerManagementGroupConfiguration
    {
        public required string GroupName { get; set; }
        public List<LockerManagementRow>? GroupLayout { get; set; }
        public bool AllowUnlock { get; set; } = false;
        public bool AllowUnlockWhenUnassigned { get; set; } = false;

        /// <summary>
        /// Optional infopoint screen type for this group: bikeLocks | courierDeliveryMail | courierDeliveryFood | cloakRoom
        /// (personalLocker is set on the controllers instead: those groups have no Locker Management tab).
        /// Missing = the group has no infopoint screen. Controllers in AeosDashboards:LockerExperiences inherit it.
        /// </summary>
        public string? CustomScreen { get; set; }
    }
}

