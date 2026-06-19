using ChaosFramework.Collections;
using ChaosFramework.Core;
using ChaosFramework.Math.Vectors;
using OpenTK.Audio.OpenAL;
using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace ChaosFramework.Sound.OpenAL
{
    public class Audio : Disposable
    {
        static readonly TimeSpan BACKGROUND_THREAD_SLEEP_SPAN = new TimeSpan(1000);

        /// <summary> Lock for OpenAL calls. </summary>
        public readonly object deviceLock;
        public float playSpeed = 1;

        readonly ALDevice device;
        readonly OpenTK.Audio.OpenAL.ALContext context;

        readonly LinkedList<Sound> newSoundQueue = new LinkedList<Sound>();
        readonly LinkedList<Sound> removeSoundQueue = new LinkedList<Sound>();
        readonly LinkedList<Sound> allSounds = new LinkedList<Sound>();

        readonly Thread soundUpdater;

        public Audio()
        {
            deviceLock = this;
            try
            {
                context = ALC.CreateContext(device = ALC.OpenDevice(null), ChaosUtil.Primitives.Array<int>.empty);
                ALC.MakeContextCurrent(context);
                (soundUpdater = new Thread(UpdateThread)).Start();
            }
            catch (DllNotFoundException)
            {
                throw new Exception("No valid OpenAL installation present.");
            }
        }

        public void AddSound(Sound sound)
        {
            lock (newSoundQueue)
                newSoundQueue.Add(sound);
        }

        public void RemoveSound(Sound sound)
        {
            lock (removeSoundQueue)
                removeSoundQueue.Add(sound);
        }

        [MethodImpl(MethodImplOptions.Synchronized)]
        public void SetListenerData(Vector3f postion, Vector3f velocity, Vector3f direction, Vector3f up, float metersPerUnit = 0.1f)
        {
            AL.Listener(ALListener3f.Position, postion.x, postion.y, postion.z);
            AL.Listener(ALListener3f.Velocity, direction.x, direction.y, direction.z);
            Vector3f at = postion + direction;
            OpenTK.Mathematics.Vector3 _up = Unsafe.As<Vector3f, OpenTK.Mathematics.Vector3>(ref up);
            OpenTK.Mathematics.Vector3 _at = Unsafe.As<Vector3f, OpenTK.Mathematics.Vector3>(ref at);
            AL.Listener(ALListenerfv.Orientation, ref _at, ref _up);
            AL.Listener(ALListenerf.EfxMetersPerUnit, metersPerUnit);
        }

        void UpdateThread()
        {
            while (alive)
            {
                Thread.Sleep(BACKGROUND_THREAD_SLEEP_SPAN);
                lock (allSounds)
                {
                    foreach (Sound snd in allSounds)
                    {
                        snd.Update();
                        this.ThrowErrors();
                    }

                    lock (newSoundQueue)
                    {
                        foreach (Sound snd in newSoundQueue)
                            allSounds.AddUnique(snd);

                        newSoundQueue.Clear();
                    }

                    lock (removeSoundQueue)
                    {
                        foreach (Sound snd in removeSoundQueue)
                            allSounds.Remove(snd);

                        removeSoundQueue.Clear();
                    }
                }
            }

            lock (allSounds)
            {
                foreach (Sound snd in allSounds)
                    snd.Dispose();
            }
        }

        [MethodImpl(MethodImplOptions.Synchronized)]
        protected override void DoDispose()
        {
            base.DoDispose();
            soundUpdater.Join();
            ALC.CloseDevice(device);
        }
    }
}
