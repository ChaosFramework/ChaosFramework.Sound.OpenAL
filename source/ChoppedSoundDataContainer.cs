using ChaosFramework.Core;
using SysCol = System.Collections.Generic;

namespace ChaosFramework.Sound.OpenAL
{
    public partial class ChoppedSoundDataContainer : Disposable
    {
        public readonly Audio audio;

        readonly SysCol.Dictionary<ChopKey, ChoppedSoundData> data;

        public ChoppedSoundDataContainer(Audio audio)
        {
            this.audio = audio;
            data = new SysCol.Dictionary<ChopKey, ChoppedSoundData>();
        }

        public ChoppedSoundData Load(SoundData source, bool makeMono = false)
            => Load(new ChopKey(source, makeMono, null));

        internal ChoppedSoundData Load(ChopKey key)
        {
            ChoppedSoundData chop;
            if (!data.TryGetValue(key, out chop))
                data[key] = chop = new ChoppedSoundData(audio, key.sound, key.markers, key.makeMono);

            return chop;
        }

        public void Clear()
        {
            foreach (ChoppedSoundData sound in data.Values)
                sound.Dispose();

            data.Clear();
        }

        protected override void DoDispose()
        {
            base.DoDispose();
            Clear();
        }
    }
}
