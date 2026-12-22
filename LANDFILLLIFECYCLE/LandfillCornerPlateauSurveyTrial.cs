#if LANDFILL_PREPARATION_TRIAL
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using Game.Simulation;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        private StringBuilder m_PlateauSurvey;
        private int2 m_PlateauFirst, m_PlateauLast;
        private int m_PlateauRow;
        private uint m_PlateauFrame;

        private void ExportCornerPlateauSurvey()
        {
            var terrain = World.GetExistingSystemManaged<TerrainSystem>().GetHeightData(waitForPending: true);
            Require(terrain.isCreated && math.all(terrain.scale > 0), "The plateau survey needs live composed terrain.");
            if (m_PlateauSurvey == null)
            {
                var outline = EntityManager.GetBuffer<LandfillPreparationOutline>(m_Facility, true);
                Require(FullCornerCapacity && outline.Length == 4 && m_Simulation.selectedSpeed == 0f,
                    "The plateau survey requires the paused full-capacity Corner 4 fixture.");
                float2 corner = outline[3].Position.xz;
                const float reach = 64f;
                float2 lo = corner, hi = corner;
                if (File.Exists(Output("corner-plateau-survey-shoulders.txt")))
                {
                    const float shoulderLength = 104f;
                    foreach (int node in new[] { 2, 0 })
                    {
                        float2 along = outline[node].Position.xz - corner;
                        float2 end = corner + math.normalizesafe(along) * math.min(math.length(along), shoulderLength);
                        lo = math.min(lo, end);
                        hi = math.max(hi, end);
                    }
                }
                m_PlateauFirst = math.max(1, PhysicalPixel(ref terrain, lo - reach));
                m_PlateauLast = math.min(terrain.resolution.xz - 2, PhysicalPixel(ref terrain, hi + reach));
                Require(math.all(m_PlateauLast > m_PlateauFirst), "The connected corner survey is outside the native grid.");
                m_PlateauRow = m_PlateauFirst.y;
                m_PlateauFrame = m_Simulation.frameIndex;
                m_PlateauSurvey = new StringBuilder("pixelX,pixelZ,worldX,worldZ,composedM\n");
            }

            Require(m_PlateauFrame == m_Simulation.frameIndex, "The simulation advanced during the connected corner survey.");
            var budget = Stopwatch.StartNew();
            for (; m_PlateauRow <= m_PlateauLast.y; m_PlateauRow++)
            {
                for (int x = m_PlateauFirst.x; x <= m_PlateauLast.x; x++)
                {
                    float2 point = new float2(x, m_PlateauRow) / terrain.scale.xz - terrain.offset.xz;
                    float height = TerrainUtils.SampleHeight(ref terrain, AtPhysicalPoint(point));
                    Require(math.isfinite(height), "A connected corner survey cell is missing its height.");
                    m_PlateauSurvey.AppendLine(FormattableString.Invariant($"{x},{m_PlateauRow},{point.x:R},{point.y:R},{height:R}"));
                }
                if (budget.Elapsed.TotalMilliseconds >= 1.5)
                {
                    m_PlateauRow++;
                    return;
                }
            }

            File.WriteAllText(Output("corner-plateau-survey.csv"), m_PlateauSurvey.ToString());
            int2 size = m_PlateauLast - m_PlateauFirst + 1;
            Log($"CORNER_PLATEAU_SURVEY node=4 cells={size.x * size.y} grid={size.x}x{size.y} frame={m_PlateauFrame}");
            if (File.Exists(Output("corner-plateau-survey-hold.txt")))
            {
                Log($"RESULT CORNER_PLATEAU_SURVEY_COMPLETE");
                m_Step = Step.Off;
                return;
            }
            Finish("CORNER_PLATEAU_SURVEY_COMPLETE");
        }
    }
}
#endif
