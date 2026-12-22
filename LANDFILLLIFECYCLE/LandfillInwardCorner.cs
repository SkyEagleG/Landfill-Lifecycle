using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    internal readonly struct LandfillInwardCorner
    {
        private const float AccountingWidth = 10.5f;
        private const float BoundaryBlend = .75f;
        private readonly float m_Advance;
        private readonly float m_InsetAdvance;
        internal readonly float Reserve;

        private LandfillInwardCorner(float advance, float insetAdvance, float run)
        {
            m_Advance = advance;
            m_InsetAdvance = insetAdvance;
            Reserve = advance > 0f
                ? math.max(AccountingWidth, (AccountingWidth + math.max(0f, -insetAdvance * run)) / advance)
                : AccountingWidth;
        }

        internal static bool TryCreate(float2 along, float2 inward, float2 neighborInward, float run, out LandfillInwardCorner corner)
        {
            corner = default;
            float advance = math.dot(along, neighborInward);
            if (!math.isfinite(run) || run <= 0f || math.abs(advance) < .05f) return false;
            corner = new LandfillInwardCorner(advance, math.dot(inward, neighborInward), run);
            return true;
        }

        internal float DistanceToBoundary(float stationFromCorner, float inset) => m_Advance > 0f
            ? math.min(stationFromCorner, m_Advance * stationFromCorner + m_InsetAdvance * inset)
            : stationFromCorner;

        internal float Factor(float stationFromCorner, float inset) =>
            math.saturate(DistanceToBoundary(stationFromCorner, inset) / BoundaryBlend);

        internal static float AlongNeighbor(float2 neighborDirection, float2 inward, float run)
        {
            float climb = math.dot(neighborDirection, inward);
            return climb > .05f ? run / climb : 0f;
        }
    }
}
