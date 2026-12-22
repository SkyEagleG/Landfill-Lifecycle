using System;

namespace LANDFILLLIFECYCLE
{
    internal sealed class CoverStageClock
    {
        internal const uint TicksPerSecond = 60;
        internal const uint DurationTicks = 40 * TicksPerSecond;
        private uint m_LastFrame;

        internal uint RemainingTicks { get; private set; }
        internal bool Paused { get; private set; }
        internal uint RemainingSeconds => (RemainingTicks + TicksPerSecond - 1) / TicksPerSecond;

        internal void Start(uint frame, uint durationTicks = DurationTicks, bool paused = false)
        {
            m_LastFrame = frame;
            RemainingTicks = durationTicks;
            Paused = paused;
        }

        internal uint Sample(uint frame, bool advance = true, uint maximumAdvance = uint.MaxValue)
        {
            uint elapsed = unchecked(frame - m_LastFrame);
            m_LastFrame = frame;
            if (Paused || !advance) return 0;
            elapsed = Math.Min(elapsed, maximumAdvance);
            RemainingTicks -= Math.Min(elapsed, RemainingTicks);
            return elapsed;
        }

        internal void TogglePause(uint frame)
        {
            Sample(frame);
            Paused = !Paused;
        }
    }
}
