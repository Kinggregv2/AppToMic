// Ducking (the same file on Windows: Duck.cs in the repo root; keep it C# 5).
// A: what gets quieter (music, a game, an app). B: what makes it quieter (your voice). Only A comes out.
using System;

namespace AppToMic
{
    class DuckNode : Node
    {
        readonly Param depth, threshold, attack, hold, release;
        double env = -100, gainDb, heldMs;

        public DuckNode()
        {
            In2 = true;
            depth = F("Turn A down by", 0, 60, 15, "dB", 0);
            threshold = F("When B is above", -70, 0, -40, "dB", 0);
            attack = F("Goes down in", 5, 1000, 40, "ms", 0, true);
            hold = F("Stays down for", 0, 3000, 300, "ms", 0);
            release = F("Comes back in", 50, 5000, 600, "ms", 0, true);
        }

        public override void Reset() { env = -100; gainDb = 0; heldMs = 0; }

        public override void Process(float[] input, float[] output)
        {
            // B's level this block (peak, so short words count)
            double pk = 0; var b = In2Buf;
            for (int i = 0; i < b.Length; i++) { double a = Math.Abs(b[i]); if (a > pk) pk = a; }
            env = pk > 0 ? 20 * Math.Log10(pk) : -100;
            double blockMs = B * 1000.0 / SR;
            bool talking = env > threshold.Value;
            if (talking) heldMs = hold.Value; else heldMs = Math.Max(0, heldMs - blockMs);
            double target = talking || heldMs > 0 ? -depth.Value : 0;
            double ms = target < gainDb ? attack.Value : release.Value;
            double from = gainDb;
            gainDb += (target - gainDb) * (1 - Math.Exp(-blockMs / Math.Max(1, ms)));
            // smooth from the last block's level to this one's, so there are no clicks
            float g0 = Db((float)from), g1 = Db((float)gainDb);
            int n = input.Length / 2;
            for (int i = 0; i < n; i++)
            {
                float g = g0 + (g1 - g0) * i / n;
                output[i * 2] = input[i * 2] * g; output[i * 2 + 1] = input[i * 2 + 1] * g;
            }
            Info = gainDb < -0.5 ? "A turned down " + (-gainDb).ToString("0") + " dB" : "A at full volume" + (env > -99 ? " · B " + env.ToString("0") + " dB" : "");
        }
    }
}
