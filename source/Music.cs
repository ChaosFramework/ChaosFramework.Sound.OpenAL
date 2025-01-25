using ChaosFramework.Collections;
using ChaosFramework.Sound.Markers;
using OpenTK.Audio.OpenAL;
using System;
using System.IO;
using System.Threading.Tasks;
using static ChaosFramework.Math.Clamping;
using SysCol = System.Collections.Generic;

namespace ChaosFramework.Sound.OpenAL
{
    using BufferOffset = Tuple<int, long>;
    using MarkerPosition = Tuple<long, Marker>;

    public class Music : Playable
    {
        class BufferedChunks
        {
            public class Info
            {
                public readonly AdvancedLinkedList<BufferOffset> bufferOffsets = new AdvancedLinkedList<BufferOffset>();
                public readonly AdvancedLinkedList<MarkerPosition> expectedMarkers = new AdvancedLinkedList<MarkerPosition>();
            }

            public Info active { get; private set; } = new Info();
            public Info inactive { get; private set; } = new Info();

            public void Swap()
            {
                Info tmp = inactive;
                inactive = active;
                active = tmp;
            }
        }

        public delegate void CrossedMarkersHandler(Music music, SysCol.IEnumerable<Marker> crossedMarkers);

        /// <summary> NVorbis seems to die if setting playcursor too close to end. Do not do that. </summary>
        private const float DO_NOT_REBUILD_VORBIS_THAT_CLOSE_TO_END = 0.9f;

        /// <summary>
        /// Number of <see cref="GetNextBufferContent"/> calls to pass before rebuilding <see cref="vorbis"/> to avoid memory leak.
        /// </summary>
        private const int EVERY_ONCE_IN_A_WHILE = 5;

        private static readonly TimeSpan UPDATE_SLEEP_TIME = new TimeSpan(1000);

        static short ConvertToShortSample(float sample)
            => (short)(sample * short.MaxValue);

        public CrossedMarkersHandler reachedMarkers;
        public event Action<Music> finished;

        readonly Audio audio;
        readonly ALFormat format;
        readonly int bytesPerSample;
        readonly float preloadBufferLength;
        readonly SysCol.Dictionary<string, string> meta;
        readonly JumpMarker loopMarker;
        readonly Stream srcStream;
        readonly int[] buffer = new int[2];
        readonly BufferedChunks chunks = new BufferedChunks();

        /// <summary> Number of <see cref="GetNextBufferContent"/> calls left before next <see cref="vorbis"/> rebuild. </summary>
        int aWhile = EVERY_ONCE_IN_A_WHILE;
        int firstInQueue = 0;
        int source;
        NVorbis.VorbisReader vorbis;
        System.Threading.Thread bufferThread;
        long currentBufferOffset, lastOffsetMarkerInBuffer;

        volatile bool update = true;

        public bool isPlaying { get; private set; }
        public bool isPaused { get; private set; }
        public long playCursor { get; private set; }

        float _playSpeed = 1;
        public float playSpeed
        {
            get { return _playSpeed; }
            set
            {
                if (_playSpeed != value)
                    lock (audio.deviceLock)
                    {
                        // arbitrary boundaries that seem to be driver related, this has never crashed
                        AL.Source(source, ALSourcef.Pitch, Clamp(0.5f, 2.0f, playSpeed));
                        audio.ThrowErrors();
                    }
                _playSpeed = value;
            }
        }

        public float volume
        {
            get
            {
                lock (audio.deviceLock)
                {
                    float gain;
                    AL.GetSource(source, ALSourcef.Gain, out gain);
                    audio.ThrowErrors();
                    return gain;
                }
            }
            set
            {
                lock (audio.deviceLock)
                {
                    AL.Source(source, ALSourcef.Gain, value);
                    audio.ThrowErrors();
                }
            }
        }

        public long numSamples => vorbis.TotalSamples;

        public override long totalSampleCount => vorbis.TotalSamples;

        readonly int _sampleRate;
        public override int sampleRate => _sampleRate;

        public Music(Audio audio, Stream srcStream, bool parseJumps = false, float preloadBufferLength = 2.1f)
        {
            this.audio = audio;
            this.srcStream = srcStream;
            this.preloadBufferLength = preloadBufferLength;
            vorbis = new NVorbis.VorbisReader(srcStream, false);
            loopMarker = new Jump(vorbis.TotalSamples - 1, 0);
            _sampleRate = vorbis.SampleRate;
            meta = Codex.Ogg.Loader.GetMeta(vorbis);
            bytesPerSample = vorbis.Channels * sizeof(short);
            format = ALFormat.Stereo16;
            if (parseJumps)
                markers.Add(Codex.Ogg.Loader.ParseMarkers(meta));

            lock (audio.deviceLock)
            {
                buffer = AL.GenBuffers(buffer.Length);
                source = AL.GenSource();
                audio.ThrowErrors();
            }
        }

        public string GetMeta(string key)
        {
            string value;
            return meta.TryGetValue(key.ToLower(), out value) ? value : null;
        }

        public SysCol.IEnumerable<SysCol.KeyValuePair<string, string>> GetAllMeta()
        {
            foreach (SysCol.KeyValuePair<string, string> comment in meta)
                yield return comment;
        }

        public void AddMarker(params Marker[] markers)
        {
            lock (base.markers)
                base.markers.Add(markers);
        }

        public void RemoveMarker(Marker marker)
        {
            lock (markers)
                markers.Remove(marker);
        }

        public float GetPlayPositionInSeconds()
            => (float)playCursor / sampleRate;

        public void Pause()
        {
            lock (audio.deviceLock)
            {
                AL.SourcePause(source);
                audio.ThrowErrors();
                isPlaying = false;
                isPaused = true;
            }
        }

        public void Resume()
        {
            lock (audio.deviceLock)
            {
                AL.SourcePlay(source);
                audio.ThrowErrors();
                isPlaying = true;
                isPaused = false;
            }
        }

        public void PlayLoop(float volume)
        {
            AddMarker(loopMarker);
            Play(volume);
        }

        void Preload()
        {
            lock (audio.deviceLock)
            {
                for (int i = 0; i < buffer.Length; i++)
                {
                    chunks.Swap();
                    short[] newData = GetNextBufferContent();
                    AL.BufferData(buffer[i], format, newData, newData.Length * sizeof(short), vorbis.SampleRate);
                    audio.ThrowErrors();
                    AL.SourceQueueBuffer(source, buffer[i]);
                    audio.ThrowErrors();
                }
            }
        }

        public void Play(float volume)
        {
            lock (audio.deviceLock)
            {
                chunks.active.expectedMarkers.Clear();
                isPlaying = true;
                int i;
                AL.GetSource(source, ALGetSourcei.BuffersQueued, out i);
                audio.ThrowErrors();
                if (i == 0)
                    Preload();

                this.volume = volume;
                AL.SourcePlay(source);
                audio.ThrowErrors();
                foreach (Marker m in markers)
                    if (m.sampleIndex > 0)
                        break;
                    else
                        chunks.active.expectedMarkers.Add(new MarkerPosition(0, m));

                bufferThread = new System.Threading.Thread(Update);
                bufferThread.Start();
            }
        }

        public void Stop()
        {
            lock (audio.deviceLock)
            {
                AL.SourceStop(source);
                audio.ThrowErrors();
            }
            isPlaying = false;
            RemoveMarker(loopMarker);
        }

        void Update()
        {
            while (update)
            {
                lock (audio.deviceLock)
                {
                    int sampleOffset;
                    AL.GetSource(source, ALGetSourcei.SampleOffset, out sampleOffset);
                    audio.ThrowErrors();

                    int bufferSize;
                    AL.GetBuffer(buffer[firstInQueue], ALGetBufferi.Size, out bufferSize);
                    audio.ThrowErrors();

                    bool soundStopped = AL.GetSourceState(source) != ALSourceState.Playing;
                    if (soundStopped)
                    {
                        if (vorbis.DecodedPosition >= vorbis.TotalSamples)
                        {
                            firstInQueue = 0;
                            isPlaying = false;
                            int numQueued;
                            AL.GetSource(source, ALGetSourcei.BuffersQueued, out numQueued);
                            audio.ThrowErrors();
                            AL.SourceStop(source);
                            audio.ThrowErrors();
                            AL.SourceUnqueueBuffers(source, numQueued);
                            audio.ThrowErrors();
                            vorbis.DecodedPosition = 0;
                            finished?.Invoke(this);

                            // TODO: Investigate whether 'Stop' leaks threads.
                            return;
                        }

                        if (isPlaying)
                            AL.SourcePlay(source);

                        audio.ThrowErrors();
                    }

                    LinkedList<Marker> crossedMarkers = new LinkedList<Marker>();
                    foreach (MarkerPosition candidate in chunks.active.expectedMarkers)
                        if (sampleOffset > candidate.Item1)
                        {
                            crossedMarkers.Add(candidate.Item2);
                            chunks.active.expectedMarkers.RemoveCurrent();
                        }

                    if (!chunks.active.bufferOffsets.empty)
                        foreach (BufferOffset offset in chunks.active.bufferOffsets)
                            if (sampleOffset > offset.Item1)
                            {
                                lastOffsetMarkerInBuffer = offset.Item1;
                                currentBufferOffset = offset.Item2;
                                chunks.active.bufferOffsets.RemoveCurrent();
                            }

                    playCursor = currentBufferOffset + sampleOffset - lastOffsetMarkerInBuffer;

                    if (!crossedMarkers.empty)
                        new Task(() => reachedMarkers?.Invoke(this, new LinkedList<Marker>(crossedMarkers))).Start();

                    if (sampleOffset > bufferSize / bytesPerSample && vorbis.DecodedPosition < vorbis.TotalSamples)
                    {
                        chunks.Swap();
                        short[] newData = GetNextBufferContent();
                        AL.SourceUnqueueBuffers(source, 1, new[] { buffer[firstInQueue] });
                        audio.ThrowErrors();
                        AL.BufferData(buffer[firstInQueue], format, newData, newData.Length * sizeof(short), vorbis.SampleRate);
                        audio.ThrowErrors();
                        AL.SourceQueueBuffer(source, buffer[firstInQueue]);
                        audio.ThrowErrors();
                        firstInQueue = (firstInQueue + 1) % buffer.Length;
                    }
                    audio.ThrowErrors();
                }
                System.Threading.Thread.Sleep(UPDATE_SLEEP_TIME);
            }
        }

        short[] GetNextBufferContent()
        {
            if (--aWhile < 0)
                RebuildVorbis();

            chunks.inactive.bufferOffsets.Clear();
            chunks.inactive.expectedMarkers.Clear();
            int numSamplesRemaining = (int)(vorbis.SampleRate * preloadBufferLength);
            float[] buffer = new float[numSamplesRemaining * vorbis.Channels];
            lock (markers)
            {
                while (numSamplesRemaining > 0)
                {
                    if (markers.list.empty)
                    {
                        chunks.inactive.bufferOffsets.Add(new BufferOffset(0, vorbis.DecodedPosition));
                        long availableSamples = (vorbis.TotalSamples - vorbis.DecodedPosition) * vorbis.Channels;
                        vorbis.ReadSamples(buffer, 0, (int)System.Math.Min(buffer.Length, availableSamples));
                        break;
                    }
                    else
                    {
                        foreach (Marker marker in markers)
                        {
                            if (marker.sampleIndex > vorbis.DecodedPosition)
                            {
                                long positionOfMarkerInFutureBuffer = marker.sampleIndex
                                    - vorbis.DecodedPosition
                                    + buffer.Length / vorbis.Channels
                                    - numSamplesRemaining;

                                chunks.inactive.expectedMarkers.Add(new MarkerPosition(positionOfMarkerInFutureBuffer, marker));

                                if (marker.sampleIndex > vorbis.DecodedPosition + numSamplesRemaining)
                                {
                                    chunks.inactive.bufferOffsets.Add(new BufferOffset(
                                        buffer.Length / vorbis.Channels - numSamplesRemaining,
                                        vorbis.DecodedPosition
                                        ));

                                    long availableSamples = vorbis.TotalSamples - vorbis.DecodedPosition;
                                    vorbis.ReadSamples(
                                        buffer,
                                        buffer.Length - numSamplesRemaining * vorbis.Channels,
                                        (int)System.Math.Min(numSamplesRemaining, availableSamples) * vorbis.Channels
                                        );

                                    goto done;
                                }
                                else if ((marker as JumpMarker)?.DoJump(this) ?? false)
                                {
                                    chunks.inactive.bufferOffsets.Add(new BufferOffset(
                                        buffer.Length / vorbis.Channels - numSamplesRemaining,
                                        vorbis.DecodedPosition
                                        ));

                                    int decoded = (int)(marker.sampleIndex - vorbis.DecodedPosition);
                                    vorbis.ReadSamples(
                                        buffer,
                                        buffer.Length - numSamplesRemaining * vorbis.Channels,
                                        decoded * vorbis.Channels
                                        );

                                    numSamplesRemaining -= decoded;

                                    long destination = ((JumpMarker)marker).Perform(this);
                                    if (destination < 0)
                                    {
                                        vorbis.DecodedPosition = totalSampleCount;
                                        goto done;
                                    }

                                    vorbis.DecodedPosition = destination;
                                    markers.list.SetSubEnumerator();
                                    foreach (Marker m in markers)
                                        if (m.sampleIndex == marker.sampleIndex)
                                            chunks.inactive.expectedMarkers.Add(new MarkerPosition(positionOfMarkerInFutureBuffer, m));
                                        else
                                            break;

                                    break;
                                }
                            }
                        }
                    }
                }
            done:;
            }

            return Array.ConvertAll(buffer, ConvertToShortSample);
        }

        void RebuildVorbis()
        {
            long pos = vorbis.DecodedPosition;
            if (pos > vorbis.TotalSamples * DO_NOT_REBUILD_VORBIS_THAT_CLOSE_TO_END)
                return;

            vorbis.Dispose();
            vorbis = new NVorbis.VorbisReader(srcStream, false);
            vorbis.DecodedPosition = pos;
            aWhile = EVERY_ONCE_IN_A_WHILE;
        }

        protected override void DoDispose()
        {
            update = false;
            bufferThread.Join();
            base.DoDispose();
            lock (audio.deviceLock)
            {
                AL.DeleteSource(source);
                AL.DeleteBuffers(buffer);
                audio.ThrowErrors();
            }
            vorbis.Dispose();
        }
    }
}
