using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace Innovatrics.SmartFace.Integrations.AeosDashboards.Infopoint
{
    /// <summary>May this person take a locker from these locker groups? Taken from AEOS, read-only.</summary>
    public sealed class LockerPermission
    {
        public bool Allowed { get; init; }
        /// <summary>From the person's locker template item: used for AssignLocker.</summary>
        public int? NetworkId { get; init; }
        public long? PresetId { get; init; }
        public int? MaximumLockers { get; init; }
        public string? TemplateName { get; init; }
        /// <summary>True when AEOS could not be asked (treated as not allowed).</summary>
        public bool CheckFailed { get; init; }

        public static readonly LockerPermission Failed = new LockerPermission { Allowed = false, CheckFailed = true };
        public static readonly LockerPermission Denied = new LockerPermission { Allowed = false };
    }

    /// <summary>
    /// A person may take a locker of a group when one of their locker templates (AEOS carrier profile → AuthorisationLocker)
    /// has a LockerAuthorisationGroup item whose authorisation group covers that locker group (e.g. template "Bike Locks"
    /// → authorisation group "Bike Locks" → locker group 8). The template item also carries the network id and preset id
    /// that AssignLocker needs. Only find* calls: findCarrierProfile per login, templates + authorisation groups cached.
    /// </summary>
    public class LockerPermissionService
    {
        private static readonly TimeSpan CatalogTtl = TimeSpan.FromMinutes(10);

        private readonly IAeosDataAdapter adapter;
        private readonly ILogger logger;
        private readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);

        private IList<ServiceReference.TemplateInfo> templates = new List<ServiceReference.TemplateInfo>();
        private IList<ServiceReference.LockerAuthorisationGroupInfo> authGroups = new List<ServiceReference.LockerAuthorisationGroupInfo>();
        private DateTime catalogLoadedUtc = DateTime.MinValue;

        public LockerPermissionService(IAeosDataAdapter adapter, ILogger logger)
        {
            this.adapter = adapter;
            this.logger = logger;
        }

        public async Task<LockerPermission> Check(long carrierId, IEnumerable<long> lockerGroupIds) =>
            (await CheckSets(carrierId, new[] { lockerGroupIds }))[0];

        /// <summary>One permission per set of locker groups, with ONE carrier-profile lookup (e.g. personal + shared).</summary>
        public async Task<LockerPermission[]> CheckSets(long carrierId, IReadOnlyList<IEnumerable<long>> sets)
        {
            try
            {
                await EnsureCatalog();
                var profile = await adapter.GetCarrierProfile(carrierId);
                var templateIds = profile?.AuthorisationLocker?.TemplateAuthorisation?
                    .Where(t => t != null).Select(t => t.TemplateId).ToHashSet() ?? new HashSet<long>();
                return sets.Select(set => Match(templateIds, set.ToHashSet())).ToArray();
            }
            catch (Exception ex)
            {
                logger.Warning("[Infopoint] Locker permission check for carrier {CarrierId} failed: {Message}", carrierId, ex.Message);
                return sets.Select(_ => LockerPermission.Failed).ToArray();
            }
        }

        private LockerPermission Match(HashSet<long> templateIds, HashSet<long> groupIds)
        {
            {
                if (groupIds.Count == 0) return LockerPermission.Denied;
                foreach (var template in templates.Where(t => templateIds.Contains(t.Id)))
                {
                    foreach (var item in template.TemplateItem ?? Array.Empty<ServiceReference.TemplateItem>())
                    {
                        if (item == null || item.AuthorisationType != ServiceReference.AuthSubject.LockerAuthorisationGroup) continue;
                        var authGroup = authGroups.FirstOrDefault(a => a.Id == item.SubjectId);
                        if (authGroup?.LockerGroupIdList == null || !authGroup.LockerGroupIdList.Any(groupIds.Contains)) continue;

                        return new LockerPermission
                        {
                            Allowed = true,
                            NetworkId = item.LockerAuthorisationGroupNetworkIdSpecified ? item.LockerAuthorisationGroupNetworkId : null,
                            PresetId = item.LockerAuthorisationPresetIdSpecified ? item.LockerAuthorisationPresetId : null,
                            MaximumLockers = item.MaximumLockersSpecified ? item.MaximumLockers : null,
                            TemplateName = template.Name
                        };
                    }
                }
                return LockerPermission.Denied;
            }
        }

        private async Task EnsureCatalog()
        {
            if (DateTime.UtcNow - catalogLoadedUtc < CatalogTtl) return;
            await gate.WaitAsync();
            try
            {
                if (DateTime.UtcNow - catalogLoadedUtc < CatalogTtl) return;
                templates = await adapter.GetTemplates("Locker");
                authGroups = await adapter.GetLockerAuthorisationGroups();
                catalogLoadedUtc = DateTime.UtcNow;
                logger.Information("[Infopoint] Locker permissions: {Templates} locker templates, {Groups} authorisation groups loaded",
                    templates.Count, authGroups.Count);
            }
            finally
            {
                gate.Release();
            }
        }
    }
}
