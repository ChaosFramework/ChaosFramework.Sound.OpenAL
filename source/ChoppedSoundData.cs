using ChaosFramework.Collections;
using ChaosFramework.Collections.Immutable;
using ChaosFramework.Core;
using OpenTK.Audio.OpenAL;
using System.Linq;
using Interop = System.Runtime.InteropServices;
using SysCol = System.Collections.Generic;

namespace ChaosFramework.Sound.OpenAL
{
    public class ChoppedSoundData : Disposable
    {
        internal struct ChopBuffer
        {
            public static int SelectAlBufferName(ChopBuffer chopBuffer)
                => chopBuffer.alBufferName;

            public readonly long startSampleIndex;
            public readonly long length;
            public readonly int alBufferName;

            public ChopBuffer(long startIndex, long length, int alBufferName)
            {
                this.startSampleIndex = startIndex;
                this.length = length;
                this.alBufferName = alBufferName;
            }
        }

        public readonly Audio audio;
        public readonly int frequency;
        public readonly long numSamples;
        public readonly short numChannels;
        public readonly ALFormat format;

        internal readonly ChopBuffer[] buffers;
        internal readonly SysCol.Dictionary<long, ChopBuffer> bufferByStartSampleIndex = new SysCol.Dictionary<long, ChopBuffer>();

        internal ChoppedSoundData(Audio audio, SoundData sound, ImmutableArray<Markers.Marker> cuePoints, bool makeMono)
        {
            this.audio = audio;
            frequency = sound.samplesPerSecond;
            numSamples = sound.numSamples;
            numChannels = (short)(makeMono ? 1 : sound.channels);
            format = sound.channels == 2 && !makeMono ? ALFormat.Stereo16 : ALFormat.Mono16;

            short[] pcmData = sound.GetPcmData(makeMono);
            bufferByStartSampleIndex.Clear();
            MarkerList markers = sound.GetMarkers() ?? new MarkerList();
            markers.Add(cuePoints);

            long lastSampleIndex = 0;
            LinkedList<long> cuts = new LinkedList<long>();
            foreach (Markers.Marker m in markers)
                if (m.sampleIndex >= numSamples)
                    break;
                else if (m.sampleIndex > lastSampleIndex)
                    cuts.Add(lastSampleIndex = m.sampleIndex);

            lock (audio.deviceLock)
            {
                int[] alBufferNames = AL.GenBuffers(cuts.length + 1);
                buffers = new ChopBuffer[alBufferNames.Length];
                Interop.GCHandle handle = Interop.GCHandle.Alloc(pcmData);
                try
                {
                    int bufferIndex = 0;
                    long previousCut = 0;
                    cuts.Add(numSamples);
                    foreach (long cut in cuts)
                    {
                        long firstSample = previousCut * numChannels;
                        long lastSample = cut * numChannels;
                        long numSamples = lastSample - firstSample;
                        AL.BufferData(
                            alBufferNames[bufferIndex],
                            format,
                            Interop.Marshal.UnsafeAddrOfPinnedArrayElement(pcmData, (int)firstSample),
                            (int)(numSamples * sizeof(short)),
                            frequency
                            );
                        audio.ThrowErrors();
                        bufferByStartSampleIndex[previousCut]
                            = buffers[bufferIndex]
                            = new ChopBuffer(previousCut, numSamples, alBufferNames[bufferIndex]);

                        bufferIndex++;
                        previousCut = cut;
                    }
                }
                finally
                {
                    handle.Free();
                }
                audio.ThrowErrors();
            }
        }

        protected override void DoDispose()
        {
            base.DoDispose();
            lock (audio.deviceLock)
            {
                AL.DeleteBuffers(buffers.Select(ChopBuffer.SelectAlBufferName).ToArray());
                audio.ThrowErrors();
            }
        }
    }
}
