#if LANDFILL_PREPARATION_TRIAL
using System;
using System.IO;
using System.Linq;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        private bool m_RatioComposedDifference;

        private void StartRatioQuote()
        {
            string accepted = File.ReadAllText(Output("accepted-grading-draft.txt")).Trim();
            Require(m_Preparation.TryPrepareGradingDraft(m_Facility, accepted, out m_ApprovedTimedDraft,
                out var mounds, out string error), error);
            EntityManager.SetComponentData(m_Facility, m_ApprovedTimedDraft);
            var saved = EntityManager.AddBuffer<LandfillGradingMound>(m_Facility);
            foreach (var mound in mounds) saved.Add(mound);
            Require(m_Preparation.QueuePlatSurvey(m_Facility), "The terrain quote survey could not start.");
            m_TimedRatio = true;
            m_Deadline = DateTime.UtcNow.AddSeconds(90);
            m_Step = Step.TimedSurvey;
        }

        private void ExportRatioQuote()
        {
            string payload = m_Preparation.ReadGradingTerrain(m_Facility, m_Preparation.ReadGradingDraft(m_Facility));
            Require(payload.Length > 0, "The survey produced no sampled terrain quote.");
            File.WriteAllText(Output("terrain-samples.json"), payload);
            File.WriteAllText(Output("profile-samples.json"), m_Preparation.ReadGradingProfiles(m_Facility));
            WriteRatioTerrainComparison(observed: false);
            Log($"RATIO_QUOTE_EXPORTED cells={m_RatioPatches.Sum(patch => patch.After.Length)} terrainBytes={payload.Length}");
            m_Deadline = DateTime.UtcNow.AddSeconds(30);
            m_Step = Step.ReloadReview;
        }

        private void WriteRatioTerrainComparison(bool observed)
        {
            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            using var original = observed && m_CornerTrial
                ? new BinaryWriter(File.Create(Output("original-ratio-design-heights.bin"))) : null;
            using (var writer = new BinaryWriter(File.Create(Output("expected-ratio-terrain.bin"))))
            {
                writer.Write(m_RatioPatches.Length);
                foreach (var patch in m_RatioPatches)
                {
                    writer.Write(patch.Min.x);
                    writer.Write(patch.Min.y);
                    writer.Write(patch.Size.x);
                    writer.Write(patch.Size.y);
                    SelectRatioPatch(patch);
                    float[] heights = observed ? ReadPhysicalHeights(ref terrain) : null;
                    ushort[] planned = patch.PlannedAfter ?? patch.After;
                    for (int index = 0; index < patch.After.Length; index++)
                    {
                        float originalHeight = patch.ComposedBefore[index] + (planned[index] - patch.Before[index]) / terrain.scale.y;
                        writer.Write(patch.After[index]);
                        writer.Write(observed ? heights[index] : originalHeight);
                        original?.Write(originalHeight);
                    }
                }
            }
            if (observed) Log($"RATIO_PRE_SAVE_TERRAIN measuredCells={m_RatioPatches.Sum(patch => patch.After.Length)}");
        }

        private void VerifyRatioReload()
        {
            m_TimedSections = Array.Empty<LandfillTimedSection>();
            if (!m_SingleMoundTrial)
                Require(World.GetExistingSystemManaged<LandfillClosureSystem>().GetPhase(m_Facility) == LandfillLifecyclePhase.Closed,
                    "The loaded landfill is no longer closed.");
            string draft = m_Preparation.ReadGradingDraft(m_Facility);
            Require(draft == File.ReadAllText(Output("accepted-grading-draft.txt")).Trim(),
                "The loaded draft or one of the saved mound centers or radii differs.");
            var moundList = EntityManager.HasBuffer<LandfillGradingMound>(m_Facility)
                ? EntityManager.GetBuffer<LandfillGradingMound>(m_Facility, true).AsNativeArray().ToArray().ToList()
                : Enumerable.Empty<LandfillGradingMound>().ToList();
            int extraSections = 0;
            if (EntityManager.HasBuffer<LandfillGradingSubsection>(m_Facility))
                foreach (var section in EntityManager.GetBuffer<LandfillGradingSubsection>(m_Facility, true))
                {
                    extraSections++;
                    foreach (var point in section.Mounds)
                        moundList.Add(new LandfillGradingMound { Edge = section.Edge, Millimetres = point });
                }
            var mounds = moundList.ToArray();
            bool automaticOutward = AutomaticallyFitsOutwardCorner && File.Exists(Output(AutomaticOutwardCells)) &&
                EntityManager.HasBuffer<LandfillGradingTopsoil>(m_Facility) && EntityManager.HasBuffer<LandfillCornerFinish>(m_Facility);
            if (m_SingleMoundTrial)
                Require((automaticOutward ? mounds.Length == 0 :
                    m_PerimeterPadTrial || IsInteriorDonorTrial || (m_CornerTrial ? mounds.Length > 0 : mounds.Length == 1)) &&
                    extraSections == 0,
                    "The reloaded grade is missing its saved receivers.");
            else
                Require((extraSections > 0 || (m_RatioSecondSite ? mounds.Length >= 1 && mounds.Length <= 5 : mounds.Length == 4)) &&
                    World.GetExistingSystemManaged<LandfillSurfacePrototype>().VerifyTimedRatioCover(m_Facility, m_WasteArea, mounds),
                    "The final native grass cap no longer covers all the saved mound footprints.");
            if (m_AdjacentCornerTrial)
            {
                var approved = EntityManager.GetComponentData<LandfillPreparationDraft>(m_Facility);
                Require(TryReadAdjacentInwardEdges(approved, out int first, out int second) &&
                    mounds.Any(mound => mound.Edge == first) && mounds.Any(mound => mound.Edge == second),
                    "The reload no longer has both approved adjacent inward grades and their receivers.");
            }
            if (IsMixedCornerTrial)
            {
                Require(IsMixedCornerDraft(EntityManager.GetComponentData<LandfillPreparationDraft>(m_Facility)) &&
                    mounds.Length == MixedMoundCount,
                    "The mixed grade or fitted receiver changed on reload.");
            }
            else if (m_PerimeterCornerTrial)
            {
                var approved = EntityManager.GetComponentData<LandfillPreparationDraft>(m_Facility);
                Require(IsWholeInwardPerimeter(approved) &&
                    (m_PerimeterPadTrial ? mounds.Length == 0 && File.Exists(Output("perimeter-pad-cells.csv")) :
                        mounds.Select(mound => (int)mound.Edge).Distinct().Count() == approved.Choices.Length / 3),
                    "The reload no longer has an approved inward grade and receiving layout for each perimeter edge.");
            }
            if (File.Exists(Output("corner-finish-reload.txt")))
            {
                Require(TestsCorner4Outward || automaticOutward, "Corner placement reload requires the verified disposable grade.");
                LoadCornerPlacementVerification();
            }
            else
            {
                Require(!RecordSecondSiteProtectionDifference("reload"),
                    "The storage outline, capacity, fences or access lanes differ on reload.");
                RecordTimedGaps(EntityManager.GetBuffer<LandfillPreparationOutline>(m_Facility, true)
                    .AsNativeArray().ToArray().Select(node => node.Position.xz).ToArray(), verify: true);
            }
            VerifyPerimeterGroundGrid("reload");
            VerifyMixedGround("reload");

            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: true);
            using var reader = new BinaryReader(File.OpenRead(Output("expected-ratio-terrain.bin")));
            string originalPath = Output("original-ratio-design-heights.bin");
            using var original = m_CornerTrial && File.Exists(originalPath)
                ? new BinaryReader(File.OpenRead(originalPath)) : null;
            int patchCount = reader.ReadInt32();
            var choices = EntityManager.GetComponentData<LandfillPreparationDraft>(m_Facility).Choices;
            bool whole = Enumerable.Range(0, choices.Length / 3).Any(edge => choices[edge * 3] == 3 && choices[edge * 3 + 2] / 6 == 0);
            Require(extraSections == 0 && !whole && !m_AdjacentCornerTrial && !IsInteriorDonorTrial && !automaticOutward
                ? patchCount == mounds.Length + 1 :
                patchCount >= mounds.Length + 1 + extraSections && patchCount <= (reader.BaseStream.Length - 4) / 22,
                "Missing saved cut or receiving terrain patches.");
            float maxError = 0f;
            float maxDesignError = 0f;
            int count = 0;
            for (int patch = 0; patch < patchCount; patch++)
            {
                m_PhysicalRecord.PatchMin = new int2(reader.ReadInt32(), reader.ReadInt32());
                m_PhysicalRecord.PatchSize = new int2(reader.ReadInt32(), reader.ReadInt32());
                Require(math.all(m_PhysicalRecord.PatchSize > 0) && math.all(m_PhysicalRecord.PatchSize <= 24), "Invalid reload comparison patch.");
                ushort[] raw = ReadPhysicalRaw();
                float[] heights = ReadPhysicalHeights(ref terrain);
                float low = float.PositiveInfinity, high = float.NegativeInfinity;
                for (int index = 0; index < raw.Length; index++)
                {
                    Require(reader.ReadUInt16() == raw[index], $"Native terrain patch {patch + 1} differs at sample {index}.");
                    float delta = heights[index] - reader.ReadSingle();
                    if (original != null)
                    {
                        Require(original.BaseStream.Length - original.BaseStream.Position >= sizeof(float),
                            "The original approved height record is incomplete.");
                        maxDesignError = math.max(maxDesignError, math.abs(heights[index] - original.ReadSingle()));
                    }
                    low = math.min(low, delta);
                    high = math.max(high, delta);
                }
                maxError = math.max(maxError, math.max(math.abs(low), math.abs(high)));
                count += raw.Length;
                Log($"RATIO_RELOAD_PATCH patch={patch + 1} samples={raw.Length} rawExact=True composedOffsetMinM={low:F5} composedOffsetMaxM={high:F5} reliefDeltaM={high - low:F5}");
            }
            Require(reader.BaseStream.Position == reader.BaseStream.Length, "Unexpected data after the reload comparison patches.");
            Require(original == null || original.BaseStream.Position == original.BaseStream.Length,
                "Unexpected data after the original approved heights.");
            m_RatioComposedDifference = original != null
                ? maxDesignError >= CornerDesignHeightTolerance : maxError >= .03f;
            if (m_SingleMoundTrial)
            {
                string comparison = m_CornerTrial ? "CORNER" : "SINGLE_MOUND";
                string protection = m_CornerTrial && m_RatioSecondSite
                    ? $"storageExact=True fenceAndLaneHorizontalExact=True curveVerticalToleranceM={CornerDesignHeightTolerance:F2}"
                    : "storageAndFencesExact=True";
                if (original != null)
                    Log($"CORNER_DESIGN_RELOAD maxOriginalDesignDeltaM={maxDesignError:F5} verticalToleranceM={CornerDesignHeightTolerance:F2}");
                Log($"{comparison}_RELOAD heightSamples={count} rawExact=True maxComposedDeltaM={maxError:F5} accessGapExact=True {protection}");
                Require(!m_RatioComposedDifference, original != null
                    ? "The visible cut or mound is at least 0.50 m from the original approved grade."
                    : "The visible cut or mound changed on reloading.");
                if (m_CornerFinishReload || TryStartCornerFinishPreview(draft)) return;
                Finish($"{comparison}_RELOAD_VERIFIED");
                return;
            }
            Log($"RATIO_CAP_RELOAD_VERIFIED closed=True grass=True mounds={mounds.Length} heightSamples={count} rawExact=True maxComposedDeltaM={maxError:F5} accessGapExact=True storageAndFencesExact=True");
            if (m_RatioTerrainTrace)
            {
                StartRatioTerrainTrace();
                return;
            }
            if (!m_RatioComposedDifference && BuildingBlendTrialRequested())
            {
                StartBuildingBlendTrial();
                return;
            }
            ShowPreparation();
            m_Deadline = DateTime.UtcNow.AddSeconds(35);
            m_Step = Step.ReloadReview;
        }
    }
}
#endif
