using System;

namespace YARG.Core.Chart
{
    /// <summary>
    /// A WLED trigger event for controlling external lights.
    /// </summary>
    public class WledEvent : VenueEvent, ICloneable<WledEvent>
    {
        /// <summary>
        /// The WLED preset index (0–255).
        /// </summary>
        public string Preset { get; }

        public WledEvent(string preset, double time, uint tick)
            : base(time, 0, tick, 0)
        {
            Preset = preset;
        }

        public WledEvent(WledEvent other) : base(other)
        {
            Preset = other.Preset;
        }

        public WledEvent Clone()
        {
            return new(this);
        }
    }
}
