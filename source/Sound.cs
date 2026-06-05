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
        readonly AdvancedLinkedList<int> queuedMarkerIndices = new AdvancedLinkedList<int>();

        long lastQueuedSampleIndex = 0;
        long totalQueuedSamples = 0;
        float oldVolume = 0;
        float oldPlaySpeed = 0;
        bool forceStop = false;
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
                    bool playing = (ALSourceState)AL.GetSource(source, ALGetSourcei.SourceState) == ALSourceState.Playing;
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
                        if ((ALSourceState)AL.GetSource(source, ALGetSourcei.SourceState) != ALSourceState.Playing)
                        {
                            playPosition = (int)chops.numSamples;
                            audio.RemoveSound(this);
                        }

                        if (updateTask != null)
                            if (updateTask.Status == TaskStatus.Created)
                                updateTask.Start();
                            else if (updateTask.IsCompleted)
                                updateTask.ContinueWith(updateAction);

                        QueueNextChops(playPosition);

                        audio.ThrowErrors();
                        prePlayPosition = playPosition;
                    }
                }
            }
        }

        void QueueNextChops(long playPosition)
        {
            LinkedList<Marker> crossedMarkers = new LinkedList<Marker>();
            int unqueueCount = 0;
            lock (markers)
            {
                while (!queuedMarkerIndices.empty)
                {
                    LinkedList<Marker> localCrossedMarkers = new LinkedList<Marker>();
                    long end = totalSampleCount;
                    markers.list.SetEnumerator(queuedMarkerIndices.first, markers.length);
                    long start = -1;
                    foreach (Marker marker in markers)
                        if (start == -1)
                            start = marker.sampleIndex;
                        else if (marker.sampleIndex > start)
                        {
                            end = marker.sampleIndex;
                            markers.list.SetSubEnumerator();
                            localCrossedMarkers.Add(marker);
                            foreach (Marker jump in markers)
                                if (jump.sampleIndex == marker.sampleIndex)
                                    localCrossedMarkers.Add(jump);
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
                        queuedMarkerIndices.RemoveAt(0);
                        unqueueCount++;
                    }
                    else
                        break;
                }

                if (!crossedMarkers.empty)
                    new Task(() => reachedMarkers?.Invoke(this, new LinkedList<Marker>(crossedMarkers))).Start();

                if (unqueueCount > 0)
                {
                    lock (audio.deviceLock)
                    {
                        if (queuedMarkerIndices.empty)
                            AL.SourceStop(source);

                        AL.SourceUnqueueBuffers(source, unqueueCount);
                        audio.ThrowErrors();
                    }

                    if (queuedMarkerIndices.empty)
                        Stop();
                }

                if (!forceStop)
                    QueueNextChunk(playPosition);
            }
        }

        void QueueNextChunk(long playPosition)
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
                                forceStop = true;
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
                            forceStop = true;
                            return;
                        }

                        int indexOfDestination = markers.list.IndexOf(startOfNextChop);
                        lastJumpDestination = lastQueuedSampleIndex - 1;

                        if (indexOfDestination < 0)
                            throw new System.Exception("Invalid Jump Destination index");

                        queuedMarkerIndices.Add(indexOfDestination);
                        totalQueuedSamples += lastQueuedSampleIndex - start;
                        lock (audio.deviceLock)
                        {
                            AL.SourceQueueBuffer(source, chops.buffers[chops.bufferBySampleIndex[start]]);
                            audio.ThrowErrors();
                        }

                        goto loop_head;
                    }
                }
            }

            lock (audio.deviceLock)
                if (!forceStop && !queuedMarkerIndices.empty && (ALSourceState)AL.GetSource(source, ALGetSourcei.SourceState) != ALSourceState.Playing)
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

        public void PlayFromBeginning(float volume)
        {
            if (!alive)
                return;

            lock (this)
            {
                Reset();
                this.volume = volume;
                lock (audio.deviceLock)
                {
                    long lastIndex = -1;
                    int bufferIndex = 0, markerIndex = 0;
                    foreach (Marker m in markers)
                    {
                        if (lastIndex < m.sampleIndex && m.sampleIndex < chops.numSamples)
                        {
                            AL.SourceQueueBuffer(source, chops.buffers[bufferIndex++]);
                            lastIndex = m.sampleIndex;
                            queuedMarkerIndices.Add(markerIndex);
                        }
                        markerIndex++;
                    }

                    lastQueuedSampleIndex = totalQueuedSamples = totalSampleCount;

                    forceStop = true;
                    prePlayPosition = 0;
                    PlaySource();
                    audio.AddSound(this);
                    audio.ThrowErrors();
                }

                Update();
            }
        }

        public void PlayChop(float volume, int chop = -1)
        {
            if (!alive)
                return;

            lock (this)
            {
                Reset();
                forceStop = true;
                this.volume = volume;
                if (chop == -1)
                    chop = Random.instance.RndInt(chops.buffers.Length - 1);

                lock (audio.deviceLock)
                {
                    AL.SourceQueueBuffer(source, chops.buffers[chop]);

                    prePlayPosition = 0;
                    PlaySource();
                    audio.ThrowErrors();
                    audio.AddSound(this);
                }

                Update();
            }
        }

        public void PlayLoop(float volume, System.Func<JumpMarker, bool> filter = null)
        {
            lock (this)
            {
                Reset();
                this.filter = filter;
                this.volume = volume;

                QueueNextChops(0);
                lock (audio.deviceLock)
                {
                    PlaySource();
                    audio.ThrowErrors();
                    audio.AddSound(this);
                }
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

                forceStop = true;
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

            forceStop = false;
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
            queuedMarkerIndices.Clear();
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
