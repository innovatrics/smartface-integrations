using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Serilog;

namespace Innovatrics.SmartFace.Integrations.AeosDashboards.Infopoint
{
    /// <summary>
    /// A configured controller resolved against the AEOS cache and the group configuration.
    /// </summary>
    public sealed class ResolvedController
    {
        public InfopointControllerOptions Options { get; init; } = new InfopointControllerOptions();
        public string ControllerId => Options.ControllerId;
        public string DisplayName => string.IsNullOrWhiteSpace(Options.Name) ? Options.ControllerId : Options.Name!;
        public string? ScreenType { get; init; }
        public List<string> Errors { get; } = new List<string>();
        public List<string> Warnings { get; } = new List<string>();
        public bool IsValid => Errors.Count == 0 && ScreenType != null;
        /// <summary>Lockers of this controller (from the cache at resolve time).</summary>
        public List<AeosLockers> Lockers { get; init; } = new List<AeosLockers>();
        /// <summary>Locker id → group name.</summary>
        public Dictionary<long, string> LockerGroupNames { get; init; } = new Dictionary<long, string>();
        /// <summary>AEOS ids of the configured locker groups (for the locker-template permission check).</summary>
        public List<long> LockerGroupIds { get; init; } = new List<long>();
        /// <summary>Lockers of Shared groups (AEOS locker function "Shared") at this controller, and those groups.</summary>
        public HashSet<long> SharedLockerIds { get; init; } = new HashSet<long>();
        public List<long> SharedGroupIds { get; init; } = new List<long>();
        public int ScreenTimeoutMs { get; init; }
    }

    /// <summary>
    /// Resolves controllers on demand from config + the in-memory cache (cheap: tens of lockers), so it always
    /// reflects the latest full reload. Never calls AEOS.
    /// </summary>
    public class InfopointRegistry
    {
        private static readonly Regex ControllerIdPattern = new Regex("^[A-Za-z0-9_-]+$", RegexOptions.Compiled);

        private readonly IOptionsMonitor<LockerExperiencesOptions> options;
        private readonly IConfiguration configuration;
        private readonly IDataOrchestrator orchestrator;
        private readonly ILogger logger;

        public InfopointRegistry(IOptionsMonitor<LockerExperiencesOptions> options, IConfiguration configuration, IDataOrchestrator orchestrator, ILogger logger)
        {
            this.options = options;
            this.configuration = configuration;
            this.orchestrator = orchestrator;
            this.logger = logger;
        }

        public LockerExperiencesOptions Options => options.CurrentValue;

        public List<LockerManagementGroupConfiguration> GetGroupConfigurations()
        {
            return configuration.GetSection("AeosDashboards:LockerManagement:GroupConfiguration")
                .Get<List<LockerManagementGroupConfiguration>>() ?? new List<LockerManagementGroupConfiguration>();
        }

        public IReadOnlyList<ResolvedController> ResolveAll()
        {
            var opts = options.CurrentValue;
            var cache = orchestrator.GetLockerCache();
            var groupConfigs = GetGroupConfigurations();
            var result = new List<ResolvedController>();

            var duplicateIds = opts.Controllers
                .GroupBy(c => c.ControllerId ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var c in opts.Controllers)
            {
                result.Add(Resolve(c, cache, groupConfigs, duplicateIds, opts));
            }
            return result;
        }

        public ResolvedController? Find(string controllerId)
        {
            return ResolveAll().FirstOrDefault(c => string.Equals(c.ControllerId, controllerId, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>The valid controller whose infopoint produced a login/logout event.</summary>
        public ResolvedController? FindByInfopoint(IEnumerable<ResolvedController> controllers, AeosLockerEvent evt)
        {
            return controllers.FirstOrDefault(c =>
                c.IsValid
                && string.Equals(c.Options.AepuHostName, evt.HostName, StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrWhiteSpace(c.Options.InfopointName)
                    || string.Equals(c.Options.InfopointName, evt.InfopointName, StringComparison.OrdinalIgnoreCase)));
        }

        /// <summary>The valid controller that owns the locker of a locker event (236/122/192).</summary>
        public ResolvedController? FindByLocker(IEnumerable<ResolvedController> controllers, long? lockerId, string? lockerName)
        {
            return controllers.FirstOrDefault(c => c.IsValid && c.Lockers.Any(l =>
                (lockerId.HasValue && l.Id == lockerId.Value)
                || (lockerName != null && string.Equals(l.Name, lockerName, StringComparison.OrdinalIgnoreCase))));
        }

        private ResolvedController Resolve(
            InfopointControllerOptions c,
            LockerCacheSnapshot cache,
            List<LockerManagementGroupConfiguration> groupConfigs,
            HashSet<string> duplicateIds,
            LockerExperiencesOptions opts)
        {
            var errors = new List<string>();
            var warnings = new List<string>();

            if (string.IsNullOrWhiteSpace(c.ControllerId) || !ControllerIdPattern.IsMatch(c.ControllerId))
            {
                errors.Add($"controllerId '{c.ControllerId}' is missing or not URL-safe (allowed: A-Z a-z 0-9 _ -).");
            }
            else if (duplicateIds.Contains(c.ControllerId))
            {
                errors.Add($"controllerId '{c.ControllerId}' is used by more than one controller.");
            }

            if (string.IsNullOrWhiteSpace(c.AepuHostName))
            {
                errors.Add("aepuHostName is missing.");
            }

            if (c.LockerGroups == null || c.LockerGroups.Count == 0)
            {
                errors.Add("lockerGroups is empty.");
            }

            // Screen type: inherited from the groups' customScreen; all groups must agree (one screen per controller).
            var screens = (c.LockerGroups ?? new List<string>())
                .Select(g => groupConfigs.FirstOrDefault(gc => string.Equals(gc.GroupName, g, StringComparison.OrdinalIgnoreCase))?.CustomScreen)
                .ToList();
            var distinctScreens = screens.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            string? screenType = null;
            var explicitType = string.IsNullOrWhiteSpace(c.ScreenType) ? null : c.ScreenType.Trim();
            if (explicitType != null)
            {
                // The controller names its screen type (groups without customScreen, e.g. personal lockers).
                if (!ScreenTypes.IsKnown(explicitType))
                {
                    errors.Add($"unknown screenType '{explicitType}' (known: {string.Join(", ", ScreenTypes.All)}).");
                }
                else if (distinctScreens.Any(x => ScreenTypes.Normalize(x) != ScreenTypes.Normalize(explicitType)))
                {
                    errors.Add($"screenType '{explicitType}' differs from its lockerGroups' customScreen ({string.Join(", ", distinctScreens)}).");
                }
                else
                {
                    screenType = ScreenTypes.Normalize(explicitType);
                }
            }
            else if (distinctScreens.Count == 0)
            {
                errors.Add("none of its lockerGroups has a customScreen in LockerManagement:GroupConfiguration.");
            }
            else if (distinctScreens.Count > 1)
            {
                errors.Add($"its lockerGroups have different customScreen values ({string.Join(", ", distinctScreens)}); one controller has one screen.");
            }
            else if (!ScreenTypes.IsKnown(distinctScreens[0]))
            {
                errors.Add($"unknown customScreen '{distinctScreens[0]}' (known: {string.Join(", ", ScreenTypes.All)}).");
            }
            else
            {
                screenType = ScreenTypes.Normalize(distinctScreens[0]!);
                if (screens.Any(s => string.IsNullOrWhiteSpace(s)))
                {
                    warnings.Add("some of its lockerGroups have no customScreen.");
                }
            }

            // Lockers: in the groups, wired to the allowed AEpu hosts.
            var lockers = new List<AeosLockers>();
            var lockerGroupNames = new Dictionary<long, string>();
            var lockerGroupIds = new List<long>();
            var sharedLockerIds = new HashSet<long>();
            var sharedGroupIds = new List<long>();
            if (cache.IsLoaded)
            {
                var hosts = (c.LockerHostNames != null && c.LockerHostNames.Count > 0)
                    ? c.LockerHostNames
                    : new List<string> { c.AepuHostName };
                var anyHost = hosts.Any(h => h == "*");
                var lockerById = cache.Lockers.ToDictionary(l => l.Id);

                foreach (var groupName in c.LockerGroups ?? new List<string>())
                {
                    var group = cache.Groups.FirstOrDefault(g => string.Equals(g.Name, groupName, StringComparison.OrdinalIgnoreCase));
                    if (group == null)
                    {
                        errors.Add($"locker group '{groupName}' does not exist in AEOS.");
                        continue;
                    }
                    lockerGroupIds.Add(group.Id);
                    foreach (var id in group.LockerIds)
                    {
                        if (lockerById.TryGetValue(id, out var locker)
                            && (anyHost || hosts.Any(h => string.Equals(h, locker.HostName, StringComparison.OrdinalIgnoreCase)))
                            && !lockerGroupNames.ContainsKey(id))
                        {
                            lockers.Add(locker);
                            lockerGroupNames[id] = group.Name;
                            if (string.Equals(group.LockerFunction, "Shared", StringComparison.OrdinalIgnoreCase))
                            {
                                sharedLockerIds.Add(id);
                                if (!sharedGroupIds.Contains(group.Id)) sharedGroupIds.Add(group.Id);
                            }
                        }
                    }
                }

                if (lockers.Count == 0 && errors.Count == 0)
                {
                    errors.Add($"no lockers of its groups are wired to {string.Join(", ", hosts)}.");
                }
            }
            else
            {
                warnings.Add("AEOS data is not loaded yet.");
            }

            var resolved = new ResolvedController
            {
                Options = c,
                ScreenType = errors.Count == 0 ? screenType : null,
                Lockers = lockers.OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase).ToList(),
                LockerGroupNames = lockerGroupNames,
                LockerGroupIds = lockerGroupIds,
                SharedLockerIds = sharedLockerIds,
                SharedGroupIds = sharedGroupIds,
                ScreenTimeoutMs = c.ScreenTimeoutMs ?? opts.ScreenTimeoutMs
            };
            resolved.Errors.AddRange(errors);
            resolved.Warnings.AddRange(warnings);
            return resolved;
        }

        public void LogValidation()
        {
            foreach (var c in ResolveAll())
            {
                if (c.IsValid)
                {
                    logger.Information("[Infopoint] Controller {ControllerId}: {ScreenType}, AEpu {Host}, {Count} lockers → /controller/{ControllerId}",
                        c.ControllerId, c.ScreenType, c.Options.AepuHostName, c.Lockers.Count, c.ControllerId);
                }
                else
                {
                    logger.Error("[Infopoint] Controller {ControllerId} is skipped: {Errors}", c.ControllerId, string.Join(" ", c.Errors));
                }
                foreach (var w in c.Warnings)
                {
                    logger.Warning("[Infopoint] Controller {ControllerId}: {Warning}", c.ControllerId, w);
                }
            }
        }

        /// <summary>
        /// Locker size per locker name, from the LockerManagement groupLayout markers: (s) small, (xl) extra large, default medium.
        /// </summary>
        public Dictionary<string, string> GetLockerSizes()
        {
            var sizes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in GetGroupConfigurations())
            {
                foreach (var row in g.GroupLayout ?? new List<LockerManagementRow>())
                {
                    foreach (var raw in (row.Row ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (raw.StartsWith("<"))
                        {
                            continue;
                        }
                        var m = Regex.Match(raw, @"^\((?<size>[a-z]+)\)(?<name>.+)$", RegexOptions.IgnoreCase);
                        if (m.Success)
                        {
                            sizes[m.Groups["name"].Value.Trim()] = m.Groups["size"].Value.ToUpperInvariant();
                        }
                        else
                        {
                            sizes[raw] = "M";
                        }
                    }
                }
            }
            return sizes;
        }
    }
}
