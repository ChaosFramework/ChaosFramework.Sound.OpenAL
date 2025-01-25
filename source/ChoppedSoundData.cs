using ChaosFramework.Collections.Immutable;
using ChaosFramework.Core;
using OpenTK.Audio.OpenAL;
using Interop = System.Runtime.InteropServices;
using SysCol = System.Collections.Generic;

namespace ChaosFramework.Sound.OpenAL
{
    public class ChoppedSoundData : Disposable
    {
        public readonly Audio audio;
        public readonly int frequency;
        public readonly long numSamples;
        public readonly short numChannels;
        public readonly ALFormat format;

        internal readonly int[] buffers;
        internal readonly SysCol.Dictionary<long, int> bufferBySampleIndex = new SysCol.Dictionary<long, int>();

        internal ChoppedSoundData(Audio audio, SoundData sound, ImmutableArray<Markers.Marker> cuePoints, bool makeMono)
        {
            this.audio = audio;
            frequency = sound.samplesPerSecond;
            numSamples = sound.numSamples;
            numChannels = (short)(makeMono ? 1 : sound.channels);
            format = sound.channels == 2 && !makeMono ? ALFormat.Stereo16 : ALFormat.Mono16;

            short[] pcmData = sound.GetPcmData(makeMono);
            bufferBySampleIndex.Clear();
            MarkerList markers = sound.GetMarkers() ?? new MarkerList();
            markers.Add(cuePoints);

            lock (audio.deviceLock)
            {
                if (markers.list.empty)
                {
                    buffers = AL.GenBuffers(1);
                    AL.BufferData(buffers[0], format, pcmData, pcmData.Length * sizeof(short), frequency);
                }
                else
                {
                    int numMarkers = markers.length;
                    if (markers.length != 1 && markers.list.last.sampleIndex == numSamples)
                        numMarkers--;

                    buffers = AL.GenBuffers(numMarkers);
                    Interop.GCHandle handle = Interop.GCHandle.Alloc(pcmData);
                    try
                    {
                        for (int i = 0; i < numMarkers; i++)
                        {
                            long firstSample = markers.list[i].sampleIndex * numChannels;
                            long lastSample = (i == markers.length - 1 ? numSamples - 1 : markers.list[i + 1].sampleIndex) * numChannels;
                            long sizeInBytes = (lastSample - firstSample) * sizeof(short);
                            AL.BufferData(
                                buffers[i],
                                format,
                                Interop.Marshal.UnsafeAddrOfPinnedArrayElement(pcmData, (int)firstSample),
                                (int)sizeInBytes,
                                frequency
                                );
                            audio.ThrowErrors();
                            bufferBySampleIndex[markers.list[i].sampleIndex] = i;
                        }
                    }
                    finally
                    {
                        handle.Free();
                    }
                }
                audio.ThrowErrors();
            }
        }

        protected override void DoDispose()
        {
            base.DoDispose();
            lock (audio.deviceLock)
            {
                AL.DeleteBuffers(buffers);
                audio.ThrowErrors();
            }
        }
    }
}
