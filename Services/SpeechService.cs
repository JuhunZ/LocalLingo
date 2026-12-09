using System.Speech.Synthesis;

namespace LocalLingo.Services;

/// <summary>用系统 SAPI 语音朗读（离线）。</summary>
public sealed class SpeechService
{
    private SpeechSynthesizer? _synth;

    public void Speak(string text, string languageCode)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        try
        {
            _synth ??= new SpeechSynthesizer { Rate = 0 };

            foreach (var voice in _synth.GetInstalledVoices())
            {
                var culture = voice.VoiceInfo.Culture;
                var match = languageCode switch
                {
                    "zh" => culture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase),
                    "ja" => culture.Name.StartsWith("ja", StringComparison.OrdinalIgnoreCase),
                    "ko" => culture.Name.StartsWith("ko", StringComparison.OrdinalIgnoreCase),
                    "en" => culture.Name.StartsWith("en", StringComparison.OrdinalIgnoreCase),
                    "ru" => culture.Name.StartsWith("ru", StringComparison.OrdinalIgnoreCase),
                    _ => culture.Name.StartsWith(languageCode, StringComparison.OrdinalIgnoreCase)
                };

                if (match && voice.Enabled)
                {
                    _synth.SelectVoice(voice.VoiceInfo.Name);
                    break;
                }
            }

            _synth.SpeakAsyncCancelAll();
            _synth.SpeakAsync(text);
        }
        catch
        {
            // 没装语音包时静默失败
        }
    }

    public void Dispose()
    {
        try
        {
            _synth?.Dispose();
        }
        catch
        {
            // ignored
        }

        _synth = null;
    }
}
