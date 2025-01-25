using OpenTK.Audio.OpenAL;
using System;

namespace ChaosFramework.Sound.OpenAL
{
    public static class ThrowErrorsExt
    {
        [System.Diagnostics.Conditional("ThrowErrors")]
        internal static void ThrowErrors(this Audio audio)
        {
            ALError error;
            lock (audio.deviceLock)
                error = AL.GetError();

            if (error != ALError.NoError)
                throw new Exception(error.ToString());
        }
    }
}
