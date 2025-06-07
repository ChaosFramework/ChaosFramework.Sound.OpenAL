using ChaosFramework.Collections;
using ChaosFramework.Collections.Immutable;
using ChaosFramework.Core;
using ChaosFramework.Sound.Markers;
using ChaosUtil.Debug;
using ChaosUtil.Primitives;
using System;
using System.Linq;
using static ChaosFramework.Math.Clamping;
using SysCol = System.Collections.Generic;

namespace ChaosFramework.Sound.OpenAL
{
    using Handler = Tuple<Sound, Wrapper<Action<Sound>>>;
    using HandlerList = AdvancedLinkedList<Tuple<Sound, Wrapper<Action<Sound>>>>;
    using Pool = SysCol.Dictionary<ChoppedSoundDataContainer.ChopKey, SoundPool.SoundPoolEntry>;

    public class SoundPool : Disposable
    {
        public class JumpInfo
        {
            public readonly ImmutableArray<JumpMarker> markers = null;

            public JumpInfo(ImmutableArray<JumpMarker> markers = null)
            {
                this.markers = markers;
            }
        }

        // only internal so it can be aliased
        internal class SoundPoolEntry
        {
            public readonly HandlerList active = new HandlerList();
            public readonly HandlerList inactive = new HandlerList();
            public Handler currentFrameSound;
        }

        readonly Audio audio;
        readonly SoundDataContainer sounds;
        readonly ChoppedSoundDataContainer choppedSounds;
        readonly Pool pool = new Pool();

        public SoundPool(Audio audio, SoundDataContainer sounds, ChoppedSoundDataContainer choppedSounds = null)
        {
            this.audio = audio;
            this.sounds = sounds;
            this.choppedSounds = choppedSounds ?? new ChoppedSoundDataContainer(audio);
        }

        /// <summary>
        ///     Play the full sound in loop from start to end.
        ///     Only raises a single marker event when looping.
        /// </summary>
        /// <param name="source"> The key of the sound to play. </param>
        /// <param name="volume"> The initial volume. </param>
        /// <param name="makeMono"> Determines whether only the first channel of the sound shall be used. </param>
        /// <param name="update"> A custom update action to be started asynchronously from the sound update thread. </param>
        /// <returns> The started sound. </returns>
        public Sound PlayFullSoundLooped(string source, float volume, bool makeMono = false, Action<Sound> update = null)
        {
            IO.Containers.AssetContainer<SoundData>.Entry sound = sounds.Load(source, this);
            Jump[] jump = new[] { new Jump(sound.content.numSamples - 1, 0) };
            return PlaySound(source, volume, makeMono, new JumpInfo(jump), update);
        }

        /// <summary> Plays a sound normally from the beginning, processing all crossed markers and jumps. </summary>
        /// <param name="source"> The key of the sound to play. </param>
        /// <param name="volume"> The initial volume. </param>
        /// <param name="makeMono"> Determines whether only the first channel of the sound shall be used. </param>
        /// <param name="jumpInfo"> Override for the markers present in the sound source. </param>
        /// <param name="update"> A custom update action to be started asynchronously from the sound update thread. </param>
        /// <returns> The started sound. </returns>
        public Sound PlaySound(string source, float volume, bool makeMono = false, JumpInfo jumpInfo = null, Action<Sound> update = null)
        {
            SoundDataContainer.Entry entry = sounds.Load(source, this);
            Sound s = GetOrCreateSound(entry, volume, makeMono, jumpInfo, update);
            s.Play(volume);
            return s;
        }

        /// <summary> Plays a single chop from start to end without any jumping or looping. </summary>
        /// <param name="source"> The key of the sound to play. </param>
        /// <param name="volume"> The initial volume. </param>
        /// <param name="makeMono"> Determines whether only the first channel of the sound shall be used. </param>
        /// <param name="chop"> The index of the chop to play or a negative value for a random chop. </param>
        /// <param name="update"> A custom update action to be started asynchronously from the sound update thread. </param>
        /// <returns> The started sound. </returns>
        public Sound PlayChop(string source, float volume, bool makeMono = false, int chop = -1, Action<Sound> update = null)
        {
            Sound s = GetOrCreateSound(sounds.Load(source, this), volume, makeMono, null, update);
            s.PlayChop(volume, chop);
            return s;
        }

        /// <summary>
        ///     Plays the sound normally starting from the given <paramref name="chop"/>,
        ///     processing all crossed markers and jumps.
        /// </summary>
        /// <param name="source"> The key of the sound to play. </param>
        /// <param name="volume"> The initial volume. </param>
        /// <param name="makeMono"> Determines whether only the first channel of the sound shall be used. </param>
        /// <param name="chop"> The index of the chop to start at or a negative value for a random chop. </param>
        /// <param name="update"> A custom update action to be started asynchronously from the sound update thread. </param>
        /// <returns> The started sound. </returns>
        public Sound PlayFromChop(string source, float volume, bool makeMono = false, int chop = -1, Action<Sound> update = null)
        {
            Sound s = GetOrCreateSound(sounds.Load(source, this), volume, makeMono, null, update);
            s.PlayFromChop(volume, chop, false);
            return s;
        }

        Sound GetOrCreateSound(SoundData entry, float volume, bool makeMono, JumpInfo jumpInfo, Action<Sound> update)
        {
            SysCol.IEnumerable<Marker> allMarkers = jumpInfo?.markers?.OfType<Marker>() ?? entry.GetMarkers();

            volume = Clamp(0, 1, volume);
            ChoppedSoundDataContainer.ChopKey key = new ChoppedSoundDataContainer.ChopKey(entry, makeMono, allMarkers);
            SoundPoolEntry poolEntry;
            if (!pool.TryGetValue(key, out poolEntry))
                pool[key] = poolEntry = new SoundPoolEntry();

            bool canReuseCurrentFrameSound = !makeMono && update == null;
            Handler chosen = null;
            if (canReuseCurrentFrameSound && poolEntry.currentFrameSound != null)
                return poolEntry.currentFrameSound.Item1;

            chosen = poolEntry.inactive.empty
                ? new Handler(new Sound(choppedSounds, key, this), new Wrapper<Action<Sound>>(update))
                : poolEntry.inactive.RemoveAt(0);

            poolEntry.active.Add(chosen);
            if (canReuseCurrentFrameSound)
                poolEntry.currentFrameSound = chosen;

            chosen.Item1.ClearEvents();
            chosen.Item1.update = update;
            return chosen.Item1;
        }

        public void Update()
        {
            MeasurementLog.StartMeasure("Update Soundpool");
            foreach (SoundPoolEntry entry in pool.Values)
            {
                entry.currentFrameSound = null;
                foreach (Handler s in entry.inactive)
                    if (!s.Item1.alive)
                        entry.inactive.RemoveCurrent();

                foreach (Handler s in entry.active)
                    if (s.Item1.alive && !s.Item1.isPlaying)
                    {
                        entry.inactive.Add(s);
                        s.Item2.value = null;
                        entry.active.RemoveCurrent();
                    }
                    else
                        s.Item2.value?.Invoke(s.Item1);
            }

            MeasurementLog.EndMeasure();
        }

        protected override void DoDispose()
        {
            base.DoDispose();
            foreach (SoundPoolEntry entry in pool.Values)
            {
                foreach (Handler s in entry.inactive)
                    s.Item1.Dispose();

                foreach (Handler s in entry.active)
                    s.Item1.Dispose();
            }

            pool.Clear();
            choppedSounds.Dispose();
        }
    }
}
