using ChaosFramework.Collections;
using ChaosFramework.Core;
using ChaosFramework.Math.Vectors;
using ChaosFramework.Sound.Markers;
using ChaosUtil.Primitives;
using OpenTK.Audio.OpenAL;
using System.Threading.Tasks;
using SysCol = System.Collections.Generic;

namespace ChaosFramework.Sound.OpenAL
{
    public sealed class Sound : Playable
    {
        const float QUEUE_MARGIN = 0.3f;

        public event System.Action<Sound> ended;
        public event System.Action<Sound, SysCol.IEnumerable<Marker>> reachedMarkers;

        public bool disposeOnFinish = false;
        public float volume = 1;
        public float playSpeed = 1;

        readonly Disposable monitor;
        readonly ChoppedSoundData chops;
        readonly int source;
        readonly AdvancedLinkedList<int> queuedChopBufferIndices = new AdvancedLinkedList<int>();

        long lastQueuedSampleIndex = 0;
        long totalQueuedSamples = 0;
        float oldVolume = 0;
        float oldPlaySpeed = 0;
        bool noMoreQueueing = false;
        int prePlayPosition = -1;

        Task updateTask;
        System.Action<Task> updateAction;
        System.Func<JumpMarker, bool> filter;

        Audio audio => chops.audio;

        System.Action<Sound> _update;
        public System.Action<Sound> update
        {
            get { return _update; }
            set
            {
                _update = value;
                if (value == null)
                    updateTask = null;
                else
                {
                    updateAction = _ => value(this);
                    if (updateTask == null)
                        updateTask = new Task(() => value(this));
                }
            }
        }

        public bool isPlaying
        {
            get
            {
                lock (audio.deviceLock)
                {
                    bool playing = AL.GetSourceState(source) == ALSourceState.Playing;
                    audio.ThrowErrors();
                    return playing;
                }
            }
        }

        public override long totalSampleCount => chops.numSamples;
        public override int sampleRate => chops.frequency;

        internal Sound(ChoppedSoundDataContainer container, ChoppedSoundDataContainer.ChopKey chopKey, Disposable monitor)
        {
            this.monitor = monitor;
            markers.Add(chopKey.markers);
            chops = container.Load(chopKey);

            lock (audio.deviceLock)
            {
                source = AL.GenSource();
                audio.ThrowErrors();
            }
        }

        public void Set3DData(Vector3f position, Vector3f velocity)
        {
            AL.Source(source, ALSource3f.Position, position.x, position.y, position.z);
            AL.Source(source, ALSource3f.Velocity, velocity.x, velocity.y, velocity.z);
        }

        public void Update()
        {
            lock (this)
            {
                if (monitor?.disposed ?? false)
                    disposeOnFinish = true;

                if (alive)
                {
                    if (disposeOnFinish && !isPlaying)
                    {
                        Dispose();
                        return;
                    }

                    lock (audio.deviceLock)
                    {
                        if (!alive)
                            return;

                        if (volume != oldVolume)
                            AL.Source(source, ALSourcef.Gain, oldVolume = volume);

                        if (playSpeed != oldPlaySpeed)
                            AL.Source(source, ALSourcef.Pitch, (oldPlaySpeed = playSpeed) * audio.playSpeed);

                        int playPosition;
                        AL.GetSource(source, ALGetSourcei.SampleOffset, out playPosition);
                        audio.ThrowErrors();
                        if (AL.GetSourceState(source) != ALSourceState.Playing)
                        {
                            playPosition = (int)chops.numSamples;
                            audio.RemoveSound(this);
                        }

                        if (updateTask != null)
                            if (updateTask.Status == TaskStatus.Created)
                                updateTask.Start();
                            else if (updateTask.IsCompleted)
                                updateTask.ContinueWith(updateAction);

                        ProcessChopsAndMarkers(playPosition);

                        audio.ThrowErrors();
                        prePlayPosition = playPosition;
                    }
                }
            }
        }

        void ProcessChopsAndMarkers(long playPosition)
        {
            LinkedList<Marker> crossedMarkers = new LinkedList<Marker>();
            int unqueueCount = 0;
            lock (markers)
            {
                while (!queuedChopBufferIndices.empty)
                {
                    LinkedList<Marker> localCrossedMarkers = new LinkedList<Marker>();
                    long end = totalSampleCount;
                    markers.list.SetEnumerator(queuedChopBufferIndices.first, markers.length);
                    long start = -1;
                    foreach (Marker marker in markers)
                        if (start == -1)
                            start = marker.sampleIndex;
                        else if (marker.sampleIndex > start)
                        {
                            end = marker.sampleIndex;
                            markers.list.SetSubEnumerator();
                            localCrossedMarkers.Add(marker);
                            foreach (Marker dupe in markers)
                                if (dupe.sampleIndex == marker.sampleIndex)
                                    localCrossedMarkers.Add(dupe);
                                else
                                    break;

                            break;
                        }

                    long len = end - start;
                    if (playPosition >= len)
                    {
                        crossedMarkers.Add(localCrossedMarkers);
                        totalQueuedSamples -= len;
                        playPosition -= len;
                        queuedChopBufferIndices.RemoveAt(0);
                        unqueueCount++;
                    }
                    else
                        break;
                }

                if (!crossedMarkers.empty)
                    new Task(() => reachedMarkers?.Invoke(this, crossedMarkers)).Start();

                if (unqueueCount > 0)
                {
                    lock (audio.deviceLock)
                    {
                        if (queuedChopBufferIndices.empty)
                            AL.SourceStop(source);

                        AL.SourceUnqueueBuffers(source, unqueueCount);
                        audio.ThrowErrors();
                    }

                    if (queuedChopBufferIndices.empty)
                        Stop();
                }

                if (!noMoreQueueing)
                    QueueNextChunks(playPosition);
            }
        }

        void QueueNextChunks(long playPosition)
        {
            long lastJumpDestination = lastQueuedSampleIndex;

        loop_head:
            if ((totalQueuedSamples - playPosition) / (float)sampleRate < QUEUE_MARGIN)
            {
                foreach (Marker marker in markers)
                {
                    if (marker.sampleIndex >= lastJumpDestination)
                    {
                        JumpMarker jump = marker as JumpMarker;
                        bool jumped = jump != null && (filter == null || filter(jump)) && jump.DoJump(this);
                        if (!jumped)
                        {
                            Marker theNextOne = markers.list.GetCurrentForeachElement(1);
                            if (theNextOne != null && theNextOne.sampleIndex == marker.sampleIndex)
                                continue;
                        }

                        long start = 0;
                        if (jumped)
                        {
                            lastJumpDestination = jump.Perform(this);
                            if (lastJumpDestination < 0)
                            {
                                noMoreQueueing = true;
                                return;
                            }
                        }
                        else
                        {
                            lastJumpDestination = start = marker.sampleIndex;
                            markers.list.SetSubEnumerator();
                        }

                        lastQueuedSampleIndex = totalSampleCount;
                        Marker startOfNextChop = null;
                        foreach (Marker maybeNext in markers)
                            if (maybeNext.sampleIndex > lastJumpDestination)
                            {
                                lastQueuedSampleIndex = maybeNext.sampleIndex;
                                if (jumped)
                                    start = (startOfNextChop = markers.list.GetCurrentForeachElement(-1)).sampleIndex;
                                else
                                    startOfNextChop = marker;

                                break;
                            }

                        if (!jumped && startOfNextChop == null)
                        {
                            startOfNextChop = marker;
                            noMoreQueueing = true;
                            return;
                        }

                        int indexOfDestination = markers.list.IndexOf(startOfNextChop);
                        lastJumpDestination = lastQueuedSampleIndex - 1;

                        if (indexOfDestination < 0)
                            throw new System.Exception("Invalid Jump Destination index");

                        queuedChopBufferIndices.Add(indexOfDestination);
                        totalQueuedSamples += lastQueuedSampleIndex - start;
                        lock (audio.deviceLock)
                        {
                            AL.SourceQueueBuffer(source, chops.bufferByStartSampleIndex[start].alBufferName);
                            audio.ThrowErrors();
                        }

                        goto loop_head;
                    }
                }
            }

            lock (audio.deviceLock)
                if (!noMoreQueueing && !queuedChopBufferIndices.empty && AL.GetSourceState(source) != ALSourceState.Playing)
                    AL.SourcePlay(source);
        }

        void PlaySource()
        {
            AL.Source(source, ALSourcei.SampleOffset, 0);
            AL.Source(source, ALSourcef.Gain, volume);
            AL.Source(source, ALSourcef.Pitch, playSpeed * audio.playSpeed);
            AL.SourcePlay(source);
            audio.ThrowErrors();
        }

        /// <summary> Play the sound from start to end without any jumping or looping. </summary>
        public void PlayFullSound(float volume)
        {
            if (!alive)
                return;

            lock (this)
            {
                Reset();
                this.volume = volume;
                lock (audio.deviceLock)
                {
                    for (int i = 0; i < chops.buffers.Length; i++)
                    {
                        AL.SourceQueueBuffer(source, chops.buffers[i].alBufferName);
                        queuedChopBufferIndices.Add(i);
                    }

                    lastQueuedSampleIndex = totalQueuedSamples = totalSampleCount;

                    noMoreQueueing = true;
                    prePlayPosition = 0;
                    PlaySource();
                    audio.AddSound(this);
                    audio.ThrowErrors();
                }

                Update();
            }
        }

        /// <summary> Play the sound normally, taking all markers into account. </summary>
        public void Play(float volume)
            => PlayFromChop(volume, 0, false);

        /// <summary> Plays a single chop from start to end without any jumping or looping. </summary>
        /// <param name="chop"> The index of the chop to play or a negative value for a random chop. </param>
        public void PlayChop(float volume, int chop = -1)
            => PlayFromChop(volume, chop, true);

        /// <summary> Plays the sound starting from the given <paramref name="chop"/>. </summary>
        /// <param name="chop"> The index of the chop to start at or a negative value for a random chop. </param>
        /// <param name="endAfter"> Determines whether the sound should continue past the given <paramref name="chop"/>. </param>
        public void PlayFromChop(float volume, int chop, bool endAfter)
        {
            if (!alive)
                return;

            if (chop < 0)
                chop = Random.instance.RndInt(chops.buffers.Length - 1);
            int alBufferName = chops.buffers[chop].alBufferName;

            lock (this)
            {
                Reset();
                noMoreQueueing = endAfter;
                this.volume = volume;

                lock (audio.deviceLock)
                {
                    AL.SourceQueueBuffer(source, alBufferName);

                    prePlayPosition = 0;
                    PlaySource();
                    audio.ThrowErrors();
                    audio.AddSound(this);
                }

                Update();
            }
        }

        public void Stop()
        {
            lock (this)
            {
                audio.RemoveSound(this);
                lock (audio.deviceLock)
                {
                    UnqueueAll();
                    audio.ThrowErrors();
                }

                noMoreQueueing = true;
                ended?.Invoke(this);
            }
        }

        void Reset()
        {
            lock (audio.deviceLock)
            {
                UnqueueAll();
                audio.ThrowErrors();
            }

            noMoreQueueing = false;
            lastQueuedSampleIndex = 0;
        }

        void UnqueueAll()
        {
            AL.SourceStop(source);

            int numQueued;
            AL.GetSource(source, ALGetSourcei.BuffersQueued, out numQueued);
            if (numQueued > 0)
            {
                AL.SourceUnqueueBuffers(source, numQueued);
                audio.ThrowErrors();
            }

            totalQueuedSamples = 0;
            queuedChopBufferIndices.Clear();
        }

        internal void ClearEvents()
        {
            ended = null;
            reachedMarkers = null;
        }

        protected override void DoDispose()
        {
            Stop();
            lock (audio.deviceLock)
            {
                audio.RemoveSound(this);
                base.DoDispose();
                AL.DeleteSource(source);
                audio.ThrowErrors();
            }
        }
    }
}
