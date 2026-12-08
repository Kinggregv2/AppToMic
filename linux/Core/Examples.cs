// Starter layouts offered by "Examples…": a small, working graph each, with a note on the canvas explaining it.
// Same text format as a saved layout. (Identical file in the Windows and Linux versions.)
namespace AppToMic
{
    static class Examples
    {
        public class Example { public string Name, About, Layout; }

        public static readonly Example[] All =
        {
            new Example { Name = "Clean mic for calls", About = "Your microphone with noise, keyboard clicks and silence taken out, evened out, into the virtual microphone.",
                Layout = "node\t1\tnote\t0\t20\tNote=Clean mic for calls.\u001eYour voice goes through noise suppression, click removal and a gate, then is evened out. In your call app, pick the virtual microphone (Linux: AppToMic-Microphone, Windows: CABLE Output) as the microphone.\nnode\t2\tmic\t0\t240\nnode\t3\tdenoise\t280\t240\nnode\t4\tdeclick\t560\t240\nnode\t5\tgate\t840\t240\nnode\t6\tcomp\t1120\t240\nnode\t7\tlimit\t1400\t240\nnode\t8\tout\t1680\t240\nlink\t2\t3\t0\t0\nlink\t3\t4\t0\t0\nlink\t4\t5\t0\t0\nlink\t5\t6\t0\t0\nlink\t6\t7\t0\t0\nlink\t7\t8\t0\t0" },
            new Example { Name = "Music + mic to Discord", About = "Your cleaned-up voice plus one app's sound (music, a game…) together into the virtual microphone.",
                Layout = "node\t1\tnote\t0\t20\tNote=Music + mic.\u001ePick the app in \"App audio\". \"Mute in my headphones\" keeps it out of your own ears; turn it off to hear it too. Turn the music down with Volume. In Discord, pick the virtual microphone (Linux: AppToMic-Microphone, Windows: CABLE Output) as the microphone.\nnode\t2\tmic\t0\t240\nnode\t3\tdenoise\t280\t240\nnode\t4\tcomp\t560\t240\nnode\t5\tapp\t0\t500\nnode\t6\tgain\t280\t500\tGain=-12\nnode\t7\tout\t900\t360\nlink\t2\t3\t0\t0\nlink\t3\t4\t0\t0\nlink\t4\t7\t0\t0\nlink\t5\t6\t0\t0\nlink\t6\t7\t0\t0" },
            new Example { Name = "Live translation", About = "You speak, the call hears it in another language. Needs the speech engine (and its translation part).",
                Layout = "node\t1\tnote\t0\t20\tNote=Live translation.\u001eSpeech to text writes down what you say, Translate turns it into the language picked in \"Translate to\", Text to speech says it. Needs the speech engine with translation and voices: click \"Speech engine\" at the top.\nnode\t2\tmic\t0\t240\nnode\t3\tdenoise\t280\t240\nnode\t4\tstt\t560\t240\nnode\t5\ttranslate\t840\t240\nnode\t6\ttts\t1120\t240\nnode\t7\tout\t1400\t240\nnode\t8\tlanguage\t560\t540\t#title=Translate to\tLanguage=eng_Latn\u001fEnglish\nlink\t2\t3\t0\t0\nlink\t3\t4\t0\t0\nlink\t4\t5\t0\t0\nlink\t5\t6\t0\t0\nlink\t6\t7\t0\t0\nlink\t8\t5\t1\t0\nlink\t8\t6\t1\t0" },
            new Example { Name = "Voice-controlled planes", About = "The louder you talk, the more fake planes fly; silent, none do (Loudness → number into Planes at once).",
                Layout = "node\t1\tnote\t0\t20\tNote=Voice-controlled planes.\u001eLoudness → number turns how loud you are into 0–30, which sets \"Planes at once\" of the Fake Doppler curves (the yellow pin on that row). Compare switches the planes off while that number is 0 (their green input), so silence means no planes. Your voice and the planes both go out.\nnode\t2\tmic\t0\t240\nnode\t3\tloudness\t280\t420\tNumber when loud=30\nnode\t4\tdecoy\t880\t420\tLoudness min=-40\tLoudness max=-30\nnode\t5\tout\t1200\t240\nnode\t6\tcompare\t580\t660\tOn when=gt\u001fA > B\tB (when nothing is wired to B)=0\nlink\t2\t3\t0\t0\nlink\t3\t4\t100\t0\nlink\t3\t6\t0\t0\nlink\t6\t4\t3\t0\nlink\t2\t5\t0\t0\nlink\t4\t5\t0\t0" },
            new Example { Name = "Random robot voice", About = "Every 3 seconds a random number decides whether you sound like a robot.",
                Layout = "node\t1\tnote\t0\t20\tNote=Random robot voice.\u001eRandom number gives 0–100 every 3 s; Compare turns on when it is above 50, and that switches the Robot voice on (its green input). Change the 50 in Compare to make it rarer or more often.\nnode\t2\tmic\t0\t240\nnode\t3\trobot\t560\t240\nnode\t4\tout\t840\t240\nnode\t5\trandom\t0\t460\tMin=0\tMax=100\tNew number every=3000\nnode\t6\tcompare\t280\t460\tOn when=gt\u001fA > B\tB (when nothing is wired to B)=50\nlink\t2\t3\t0\t0\nlink\t3\t4\t0\t0\nlink\t5\t6\t0\t0\nlink\t6\t3\t3\t0" },
        };
    }
}
