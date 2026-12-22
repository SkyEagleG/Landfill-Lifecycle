#if LANDFILL_PREPARATION_TRIAL
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        private const string EditorEarthworkPlan = "editor-earthwork-plan.txt";
        private bool HasEditorEarthworkPlan => m_PerimeterCornerTrial && File.Exists(Output(EditorEarthworkPlan));
        internal bool OffersEditorEarthwork(Entity site) => UsesTimedButton(site) && m_PerimeterCornerTrial &&
            File.Exists(Output("enable-editor-earthwork.txt")) && File.Exists(Output("editor-earthwork-probes.csv"));

        internal void ClearEditorEarthwork(Entity site)
        {
            if (OffersEditorEarthwork(site) && HasEditorEarthworkPlan)
                File.Delete(Output(EditorEarthworkPlan));
        }

        internal string StageEditorEarthwork(Entity site, string draft, LandfillPreparationDraft choices,
            IReadOnlyList<LandfillGradingTopsoil> topsoil, string payload)
        {
            if (!OffersEditorEarthwork(site) || m_Step != Step.TimedButtonWaiting)
                return "The native grading preview is unavailable for this landfill.";
            if (string.IsNullOrEmpty(payload) || payload.Length > 150000 || draft.Contains("~") ||
                m_Preparation.ReadGradingTerrain(site, draft).Length == 0)
                return "Refresh the survey and approve one grading section per edge.";
            string[] lines = payload.Split('\n');
            string[] budget = lines[0].Split(',');
            if (lines.Length < 32 || lines.Length >= 3800 || budget.Length != 2 ||
                !int.TryParse(budget[0], NumberStyles.None, CultureInfo.InvariantCulture, out int expectedCut) ||
                !int.TryParse(budget[1], NumberStyles.None, CultureInfo.InvariantCulture, out int expectedFill) ||
                expectedCut <= 0 || expectedFill <= 0)
                return "The grade needs a measured cut and shoulder fill.";

            var terrain = m_PhysicalTerrain.GetHeightData(waitForPending: false);
            if (!terrain.isCreated) return "Terrain heights are unavailable. Try approving again.";
            var keys = new HashSet<int2>();
            var approved = new List<string> { draft, lines[0] };
            int cut = 0, fill = 0, importedFill = 0;
            int rowIndex = 0;
            int edgeCount = EntityManager.GetBuffer<LandfillPreparationOutline>(site, true).Length;
            foreach (string row in lines.Skip(1).Concat(File.ReadLines(Output("editor-earthwork-probes.csv"))))
            {
                string[] fields = row.Split(',');
                if (fields.Length != 5 || !Read(0, out int x) || !Read(1, out int z) || !Read(2, out int region) ||
                    !Read(3, out int delta) || !Read(4, out int edge))
                    return "A proposed grading cell is invalid.";
                bool probe = IsMixedGroundProbe(region);
                if (probe != (++rowIndex >= lines.Length))
                    return "The approved grade must leave the test ground probes untouched.";
                int2 pixel = new int2(x, z);
                if (!math.all(pixel >= 1) || !math.all(pixel < terrain.resolution.xz - 1) || !keys.Add(pixel) ||
                    Math.Abs((long)delta) >= 2048 || (probe ? delta != 0 || edge != -1 :
                    (region < 0 || region > 3) && region != 13 || edge < 0 || edge >= edgeCount ||
                    region == 13 && choices.Choices[edge * 3] != 2 ||
                    (region % 2 == 0 ? delta >= 0 : delta <= 0)))
                    return "A grading cell overlaps protected ground or falls outside the native grid.";
                approved.Add(FormattableString.Invariant(
                    $"{x},{z},{region},{delta},{edge},{terrain.heights[z * terrain.resolution.x + x]}"));
                if (delta < 0) cut -= delta;
                else
                {
                    fill += delta;
                    if (delta > 0 && choices.Choices[edge * 3] == 2) importedFill += delta;
                }

                bool Read(int index, out int value) => int.TryParse(fields[index], NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out value);
            }
            if (keys.Count >= 4000 || cut != expectedCut || fill != expectedFill)
                return "The proposed cells do not match the displayed cut and fill budget.";
            if (cut <= fill - importedFill)
                return "The waste cut must cover the waste shoulders and leave a measured amount for the fitted receiver.";
            if (!ImportedGradingSoilMatches(topsoil.Sum(line => line.Volume), importedFill, ref terrain))
                return "The imported topsoil estimate does not match the approved terrain cells.";
            string path = Output(EditorEarthworkPlan);
            string temporary = path + ".pending";
            try
            {
                File.WriteAllLines(temporary, approved);
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            catch (IOException)
            {
                return "The construction plan could not be recorded. Approve the draft again.";
            }
            Log($"EDITOR_EARTHWORK_RECORDED cutUnits={cut} fillUnits={fill} cells={keys.Count}");
            return "";
        }

        private static bool ImportedGradingSoilMatches(double quote, int units, ref TerrainHeightData terrain)
        {
            double measured = units / ((double)terrain.scale.x * terrain.scale.y * terrain.scale.z);
            return Math.Abs(quote - measured) <= Math.Max(.01, measured * .00001);
        }

        private string SharedEarthworkHeader => Output(HasEditorEarthworkPlan ? EditorEarthworkPlan : "shared-earthwork-draft.txt");

        private bool MatchesSharedEarthworkDraft(LandfillPreparationDraft draft)
        {
            string[] lines = File.ReadLines(SharedEarthworkHeader).Take(2).ToArray();
            if (lines.Length != 2 || draft.Choices.Length == 0 || draft.Choices.Length % 3 != 0)
                return false;
            string approved = draft.Survey.ToString(CultureInfo.InvariantCulture) + ":" +
                string.Join(",", Enumerable.Range(0, draft.Choices.Length).Select(index => draft.Choices[index]));
            return string.Equals(approved, lines[0].Split('|')[0], StringComparison.Ordinal);
        }

        private readonly struct SharedEarthworkFootprint
        {
            private readonly float2 m_Start, m_Along, m_Inward;
            private readonly float m_From, m_To, m_InnerRun, m_OuterRun;

            public SharedEarthworkFootprint(float2 start, float2 along, float2 inward, float from, float to,
                float innerRun, float outerRun)
            {
                m_Start = start;
                m_Along = along;
                m_Inward = inward;
                m_From = from;
                m_To = to;
                m_InnerRun = innerRun;
                m_OuterRun = outerRun;
            }

            public bool Contains(float2 point, bool cut, bool crestFill)
            {
                var offset = point - m_Start;
                float station = math.dot(offset, m_Along), inset = math.dot(offset, m_Inward);
                float distance = cut || crestFill ? inset : -inset;
                float limit = crestFill ? LandfillPreparationSystem.MaxGradeRun : cut ? m_InnerRun : m_OuterRun;
                return station >= m_From - .02f && station <= m_To + .02f && distance > 0f &&
                    limit > 0f && distance <= limit + .1f;
            }
        }

        private SharedEarthworkFootprint[] ReadSharedEarthworkFootprints(float2[] outline)
        {
            var profiles = m_Preparation.ReadSurveyGradeProfiles(m_Facility);
            var result = new SharedEarthworkFootprint[outline.Length];
            float winding = 0f;
            for (int edge = 0; edge < outline.Length; edge++)
            {
                float2 a = outline[edge], b = outline[(edge + 1) % outline.Length];
                winding += a.x * b.y - a.y * b.x;
            }
            int active = 0, receivingShoulders = 0;
            for (int edge = 0; edge < outline.Length; edge++)
            {
                int treatment = m_ApprovedTimedDraft.Choices[edge * 3];
                if (treatment == 0) continue;
                int ratio = LandfillPreparationSystem.DraftRatio(m_ApprovedTimedDraft.Choices[edge * 3 + 1]);
                var a = outline[edge];
                var segment = outline[(edge + 1) % outline.Length] - a;
                float length = math.length(segment);
                Require(treatment >= 2 && treatment <= 4 && ratio >= 2 && length > .1f && winding != 0f,
                    "An active slope is invalid in the shared grading plan.");
                LandfillPreparationSystem.ReadGradingEdgeRange(m_ApprovedTimedDraft.Choices[edge * 3 + 2], length,
                    out float from, out float to);
                bool shoulder = treatment == 2 || treatment == 4;
                if (shoulder)
                {
                    Require(from > .1f && to < length - .1f,
                        "Leave both outward ends inside the surveyed edge until the exterior corner transition can be built.");
                    receivingShoulders++;
                }
                float profileFrom = !shoulder && from == 0f ? 7f : from;
                float profileTo = !shoulder && to >= length ? length - 7f : to;
                Require(LandfillPreparationSystem.ReadInwardGradeRise(profiles, edge, profileFrom, profileTo, out float rise),
                    "The shared grading plan needs current surveyed heights.");
                float inner = treatment == 2 ? 0f : rise * ratio * (treatment == 4 ? .5f : 1f);
                float outer = treatment == 3 ? 0f : rise * ratio * (treatment == 4 ? .5f : 1f);
                Require(math.max(inner, outer) <= LandfillPreparationSystem.MaxGradeRun,
                    "The shared grading plan exceeds the width of the sampled terrain.");
                float2 along = segment / length;
                if (HasEditorEarthworkPlan && treatment == 2) outer = LandfillPreparationSystem.MaxGradeRun;
                result[edge] = new SharedEarthworkFootprint(a, along, new float2(-along.y, along.x) * math.sign(winding),
                    from, to, inner, outer);
                active++;
            }
            Require(active >= 2 && receivingShoulders > 0, "The shared grading test needs a mixed plan with at least one shoulder.");
            return result;
        }

        private void VerifySharedEarthworkBudget(IEnumerable<(int Delta, int Edge)> deltas)
        {
            string[] fields = File.ReadLines(SharedEarthworkHeader).Skip(1).First().Split(',');
            Require(fields.Length == 2, "The shared grading budget is missing.");
            int cut = 0, fill = 0, importedFill = 0;
            foreach (var (delta, edge) in deltas)
            {
                if (delta < 0) cut -= delta;
                else if (delta > 0)
                {
                    fill += delta;
                    if (HasEditorEarthworkPlan && m_ApprovedTimedDraft.Choices[edge * 3] == 2) importedFill += delta;
                }
            }
            Require(cut == int.Parse(fields[0], CultureInfo.InvariantCulture) &&
                fill == int.Parse(fields[1], CultureInfo.InvariantCulture),
                "The native terrain edits differ from the displayed cut and fill budget.");
            Require(cut > fill - importedFill && fill > 0, "The approved cuts cannot supply the waste shoulders and the receiving mound.");
            Log($"SHARED_EARTHWORK_BUDGET cutUnits={cut} fillUnits={fill} importedUnits={importedFill} receivingUnits={cut - fill + importedFill}");
        }
    }
}
#endif
