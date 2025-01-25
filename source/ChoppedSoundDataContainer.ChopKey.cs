using ChaosFramework.Collections.Immutable;
using ChaosFramework.Sound.Markers;
using ChaosUtil.Primitives;
using SysCol = System.Collections.Generic;

namespace ChaosFramework.Sound.OpenAL
{
    partial class ChoppedSoundDataContainer
    {
        public const string DEFAULT_START_MARKER_NAME = "ChaosFramework.Sound.Start";
        public const string DEFAULT_END_MARKER_NAME = "ChaosFramework.Sound.End";

        internal class ChopKey
        {
            public readonly SoundData sound;
            public readonly bool makeMono;
            public readonly ImmutableArray<Marker> markers;

            readonly long[] chopPoints;

            public ChopKey(SoundData sound, bool makeMono, SysCol.IEnumerable<Marker> markers)
            {
                this.sound = sound;
                this.makeMono = makeMono;

                // generate default markers potentially necessary for chopping
                {
                    Collections.LinkedList<Marker> extendedMarkers = new Collections.LinkedList<Marker>(markers);
                    extendedMarkers.Insert(0, new CuePoint(0, DEFAULT_START_MARKER_NAME));
                    extendedMarkers.Add(new CuePoint(sound.numSamples, DEFAULT_END_MARKER_NAME));
                    this.markers = extendedMarkers.ToArray();
                }

                // find unique chop points and order them
                {
                    Collections.LinkedList<long> chopPoints = new Collections.LinkedList<long>();
                    foreach (Marker m in this.markers)
                        if (!chopPoints.Contains(m.sampleIndex))
                            chopPoints.AddSorted(m.sampleIndex);

                    this.chopPoints = chopPoints.ToArray();
                }
            }

            public static bool operator ==(ChopKey a, ChopKey b)
            {
                if (a == default(object) ^ b == default(object)) return false;
                if (a == default(object) && b == default(object)) return true;
                return a.Equals(b);
            }

            public static bool operator !=(ChopKey a, ChopKey b)
                => !(a == b);

            public override bool Equals(object obj)
                => Equals(obj as ChopKey);

            public bool Equals(ChopKey obj)
                => obj != null
                && obj.sound == sound
                && obj.makeMono == makeMono
                && obj.chopPoints.CompareValueEquality(chopPoints);

            public override int GetHashCode()
                => (int)sound.numSamples ^ (makeMono.GetHashCode() << 31) ^ (markers.length << 16);
        }
    }
}
