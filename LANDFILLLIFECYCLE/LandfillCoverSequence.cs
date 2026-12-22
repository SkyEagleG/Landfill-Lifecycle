using System;
using System.Collections.Generic;
using Game.Common;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;

namespace LANDFILLLIFECYCLE
{
    public partial class LandfillSurfacePrototype
    {
        private enum CoverKind { Grass = 1, Sand, Dirt, Gravel, Resin, LightStone, Clay, Liner, Pavement, DarkSand }
        private static readonly CoverKind[] LegacyKinds =
            { CoverKind.Dirt, CoverKind.Gravel, CoverKind.Resin, CoverKind.Dirt, CoverKind.Grass };
        private static readonly CoverKind[] CappingKinds =
            { CoverKind.Clay, CoverKind.Liner, CoverKind.DarkSand, CoverKind.Dirt, CoverKind.Grass };
        private static readonly int[] CoverSeconds = { 20, 48, 40, 24, 36 };
        private static readonly string[] CurrentLabels =
            { "Compacted clay", "Geomembrane", "Drainage aggregate", "Protective soil", "Established vegetation" };
        private bool LegacyCap => m_ResolvedCappingKinds != null && m_ResolvedCappingKinds[2] == CoverKind.Resin;
        private string[] CoverLabels => LegacyCap ? LegacyLabels : CurrentLabels;
        private static readonly string[] LegacyLabels =
            { "Compacted clay", "Drainage aggregate", "Geomembrane", "Protective soil", "Established vegetation" };
        private static readonly string[][] CoverNames =
        {
            new[] { Grass }, new[] { Sand },
            new[] { "Park Dirt Surface 01", "Dirt Surface", "Dirt Surface 01", "Park Surface Dirt", "Park Dirt Surface" },
            new[] { "Gravel Surface", "Gravel Surface 01", "Park Surface Gravel", "Gravel" },
            new[] { "Park Resin Surface 01", "Resin Surface", "Resin Surface 01", "Park Surface Resin", "Park Resin Surface" },
            new[] { "Light Stone Surface", "Stone Light Surface", "Park Surface Light Stone", "Park Light Stone Surface" },
            new[] { "LL Compacted Red Clay" }, new[] { "LL Satin Black Geomembrane" },
            new[] { "Pavement Surface 01" }, new[] { "Sand Surface 02" },
        };
        private static readonly string[][] CoverIcons =
        {
            Array.Empty<string>(), Array.Empty<string>(),
            new[] { "SurfaceDirt.svg" }, new[] { "SurfaceGravel.svg", "SurfaceGravel01.svg" },
            new[] { "SurfaceResin.svg" }, new[] { "SurfaceLightStone.svg" },
        };

        private EntityQuery m_CoverPrefabs;
        private CoverKind m_TimedCoverKind;
        private int m_CappingCoverIndex;
        private int[] m_CappingSeconds;
        private CoverKind[] m_ResolvedCappingKinds;

        private string FirstCoverLabel => StartingCappingCover || m_CappingStep == CappingStep.BeforeCover
            ? (m_CappingStaged ? CoverLabels[0] : "Grass") : "Grass";
        private string LastPlacedLabel => SwappingCappingCover ? CoverLabels[m_CappingCoverIndex] : "Grass";
        private string NextCoverLabel => lateSwapSite!=Entity.Null ? (lateToGrass?"Grass":"Dirt") : SwappingCappingCover ? CoverLabels[m_CappingCoverIndex + 1] : "Sand";
        private CoverKind NextCoverKind => lateSwapSite!=Entity.Null ? (lateToGrass?CoverKind.Grass:CoverKind.Dirt) : SwappingCappingCover ? m_ResolvedCappingKinds[m_CappingCoverIndex + 1] : CoverKind.Sand;

        private bool TryResolveCover(CoverKind kind, out Entity entity)
        {
            int slot = (int)kind - 1;
            entity = Entity.Null;
            if (slot < 0 || slot >= CoverNames.Length) return false;
            foreach (string name in CoverNames[slot])
                if (FindSurface(name, out entity)) return true;
            entity = Entity.Null;
            bool custom = kind == CoverKind.Clay || kind == CoverKind.Liner;
            if (!custom && (slot >= CoverIcons.Length || CoverIcons[slot].Length == 0)) return false;

            using var candidates = m_CoverPrefabs.ToEntityArray(Allocator.Temp);
            foreach (Entity candidate in candidates)
            {
                if (!SupportedSurface(candidate) || !m_Prefabs.TryGetPrefab<SurfacePrefab>(candidate, out var surface)) continue;
                if (custom)
                {
                    // Imported names can include the pack/category prefix and a Surface suffix.
                    string name = surface.name;
                    if (name.EndsWith(" Surface", StringComparison.OrdinalIgnoreCase))
                        name = name.Substring(0, name.Length - 8);
                    string id = CoverNames[slot][0];
                    if (!name.Equals(id, StringComparison.OrdinalIgnoreCase) &&
                        !name.EndsWith(" " + id, StringComparison.OrdinalIgnoreCase)) continue;
                    if (entity != Entity.Null) return false;
                    entity = candidate;
                    continue;
                }
                if (!surface.TryGet<UIObject>(out var ui) || string.IsNullOrEmpty(ui.m_Icon)) continue;
                foreach (string icon in CoverIcons[slot])
                {
                    if (!ui.m_Icon.EndsWith("/" + icon, StringComparison.OrdinalIgnoreCase) &&
                        !ui.m_Icon.Equals(icon, StringComparison.OrdinalIgnoreCase)) continue;
                    // Do not choose an arbitrary surface if two prefabs share the icon.
                    if (entity != Entity.Null && entity != candidate) return false;
                    entity = candidate;
                }
            }
            return entity != Entity.Null;
        }

        internal bool TryResolveGradingDirt(out Entity entity) => TryResolveCover(CoverKind.Dirt, out entity);

        private bool SupportedSurface(Entity prefab) =>
            Live(prefab) && EM.HasComponent<AreaData>(prefab) && EM.GetComponentData<AreaData>(prefab).m_Archetype.Valid &&
            EM.HasComponent<AreaGeometryData>(prefab) && EM.GetComponentData<AreaGeometryData>(prefab).m_Type == Game.Areas.AreaType.Surface &&
            !EM.HasComponent<StorageAreaData>(prefab) &&
            (!EM.HasBuffer<SubArea>(prefab) || EM.GetBuffer<SubArea>(prefab, true).Length == 0);

        private CoverKind[] ResolveCappingKinds(Entity facility, bool legacy = false)
        {
            var resolved = (CoverKind[])(legacy ? LegacyKinds : CappingKinds).Clone();
            // Resolve each stage once for the whole site, including exterior pieces.
            var labels = legacy ? LegacyLabels : CurrentLabels;
            var ring = Ring(Source(facility));
            for (int i = 0; i < resolved.Length; i++)
            {
                if (resolved[i] is CoverKind.Clay or CoverKind.Liner or CoverKind.DarkSand)
                {
                    try
                    {
                        Require(TryResolveCover(resolved[i], out var custom), "missing or ambiguous prefab");
                        Require(!EM.HasBuffer<Game.Prefabs.SubObject>(custom) ||
                            EM.GetBuffer<Game.Prefabs.SubObject>(custom, true).Length == 0, "attached props");
                        Validate(ring, custom);
                    }
                    catch (InvalidOperationException error)
                    {
                        resolved[i] = resolved[i] switch
                        {
                            CoverKind.Clay => CoverKind.Dirt,
                            CoverKind.Liner => CoverKind.Pavement,
                            _ => CoverKind.Sand
                        };
                        Mod.log.Info($"CAP FALLBACK {labels[i]} → {resolved[i]} ({error.Message})");
                    }
                }
                if (resolved[i] == CoverKind.Gravel && !TryResolveCover(CoverKind.Gravel, out _))
                    resolved[i] = CoverKind.LightStone;
                Require(TryResolveCover(resolved[i], out Entity prefab),
                    $"The {labels[i]} surface prefab is unavailable or ambiguous");
                Validate(ring, prefab);
                if (i < resolved.Length - 1)
                    Require(!EM.HasBuffer<Game.Prefabs.SubObject>(prefab) || EM.GetBuffer<Game.Prefabs.SubObject>(prefab, true).Length == 0,
                        $"The {labels[i]} surface prefab creates attached props and cannot be safely swapped");
                Mod.log.Info($"V5.16 CAP SURFACE facility={facility} stage={i + 1} material={labels[i]} prefab={m_Prefabs.GetPrefab<SurfacePrefab>(prefab).name}");
            }
            return resolved;
        }

        private HashSet<Entity> KnownCoverPrefabs()
        {
            var known = new HashSet<Entity>();
            for (int i = 1; i <= CoverNames.Length; i++)
                if (TryResolveCover((CoverKind)i, out Entity prefab)) known.Add(prefab);
            return known;
        }

        private bool IsKnownCover(Entity area, HashSet<Entity> prefabs)
        {
            if (!Exists(area) || !EM.HasComponent<PrefabRef>(area)) return false;
            Entity prefab = EM.GetComponentData<PrefabRef>(area).m_Prefab;
            return prefabs.Contains(prefab) && IsCover(area, prefab);
        }

        private int[] CappingSecondsFor(Entity facility, int timeScale)
        {
            if (Setting.FastWork)
            {
                var fast = new int[CoverSeconds.Length + 1];
                for (int i = 0; i < fast.Length; i++) fast[i] = 2;
                return fast;
            }
            float area = ConversionArea(facility);
            double sizeFactor = area <= 0 ? 1.0 : area < 12000 ? 0.9 : area > 120000 ? 1.15 : 1.0;
            var seconds = new int[CoverSeconds.Length + 1];
            for (int i = 0; i < CoverSeconds.Length; i++)
                seconds[i] = (int)Math.Round(CoverSeconds[i] * sizeFactor) * timeScale;
            seconds[CoverSeconds.Length] = (int)(CappingDelayTicks / CoverStageClock.TicksPerSecond) * timeScale;
            return seconds;
        }

        internal int GrassSeconds(Entity site) => CappingSecondsFor(site,LandfillWorkPolicy.CurrentTimeScale)[CoverSeconds.Length-1];

        internal string CappingTimeEstimate(Entity selected)
        {
            int[] seconds = selected == m_CappingFacility && m_CappingSeconds != null
                ? m_CappingSeconds : CappingSecondsFor(selected, LandfillWorkPolicy.CurrentTimeScale);
            return "[" + string.Join(",", seconds) + "]";
        }

        private uint StageDuration(int index) => (uint)m_CappingSeconds[index] * CoverStageClock.TicksPerSecond;

        private void StartNextCover(Entity facility, Entity cover, CoverKind kind, uint delay)
        {
            m_TimedFacility = facility;
            m_TimedCover = cover;
            m_TimedCoverKind = kind;
            m_LastSwapCheck = m_Simulation.frameIndex;
            m_SwapAttempts = 0;
            m_SwapRetryPending = m_RetryWindowActive = m_AwaitingRetryApproval = false;
            m_StageClock.Start(m_LastSwapCheck, delay);
            if (SwappingCappingCover) BeginCapDelivery(m_LastSwapCheck);
            m_TimedMessage = $"Waiting to place {NextCoverLabel}.";
            Mod.log.Info($"STAGE START facility={facility} cover={cover} stage={m_CappingCoverIndex + 1} " +
                $"next={NextCoverLabel} frame={m_LastSwapCheck} delayTicks={delay} speed={m_Simulation.selectedSpeed}");
        }
    }
}
