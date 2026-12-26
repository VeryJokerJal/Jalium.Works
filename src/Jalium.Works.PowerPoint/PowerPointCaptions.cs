using System.Globalization;
using System.Xml;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public enum PowerPointCaptionPosition { Bottom, Top }
public enum PowerPointCaptionState { Ready, Connecting, Showing, Delayed, Disconnected, Completed, Stopped }
public enum PowerPointTranslationState { Off, Waiting, Ready, Delayed, Unavailable }

public sealed record PowerPointCaptionOptions(string SpokenLanguage = "zh-CN", string? TranslationLanguage = null,
    PowerPointCaptionPosition Position = PowerPointCaptionPosition.Bottom);

/// <summary>Increasing sequence numbers identify utterances. Null text is a heartbeat, empty text clears the screen.</summary>
public sealed record PowerPointCaptionMessage(long Sequence, string? Text, string Speaker = "",
    bool Final = true, TimeSpan Latency = default);

/// <summary>A host-controlled live source. Report a heartbeat during pauses and respect cancellation.</summary>
public interface IPowerPointCaptionProvider
{
    Task StreamAsync(string spokenLanguage, IProgress<PowerPointCaptionMessage> messages, CancellationToken token);
}

/// <summary>Only final caption words and language tags are submitted for translation.</summary>
public interface IPowerPointCaptionTranslator
{
    Task<string> TranslateAsync(string text, string fromLanguage, string toLanguage, CancellationToken token);
}

public sealed record PowerPointCaptionFrame(string Text, string Translation, PowerPointCaptionPosition Position,
    PowerPointCaptionState State, PowerPointTranslationState TranslationState, TimeSpan Latency);

/// <summary>Transient presentation captions. This session never holds a deck, notes, or a document session.</summary>
public sealed class PowerPointCaptionSession : IDisposable
{
    private enum Input { Live, Track, Manual }
    private readonly object _gate = new();
    private readonly Input _input;
    private readonly TimeProvider _clock;
    private readonly IPowerPointCaptionTranslator? _translator;
    private readonly TimedTextTrack? _track;
    private readonly TimeSpan[] _boundaries;
    private int _region = -1;
    private CancellationTokenSource? _source, _translation;
    private PowerPointCaptionState _state;
    private PowerPointTranslationState _translationState;
    private long _seen, _received, _requested, _sequence = -1;
    private bool _final;
    private TimeSpan _latency;
    private string _text = "", _translated = "", _words = "";
    public PowerPointCaptionOptions Options { get; }

    private PowerPointCaptionSession(Input input, PowerPointCaptionOptions options,
        IPowerPointCaptionTranslator? translator, TimeProvider? clock, TimedTextTrack? track = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Enum.IsDefined(options.Position)) throw new ArgumentOutOfRangeException(nameof(options));
        string source = Normalize(options.SpokenLanguage);
        string? target = options.TranslationLanguage is { } language ? Normalize(language) : null;
        Options = options with { SpokenLanguage = source, TranslationLanguage = source == target ? null : target };
        _input = input;
        _track = track;
        _boundaries = track is null ? [] :
            [.. track.Cues.Select(c => c.Start).Concat(track.Cues.Select(c => c.End)).Distinct().Order()];
        _translator = translator;
        _clock = clock ?? TimeProvider.System;
        _seen = _received = _clock.GetTimestamp();

        static string Normalize(string tag)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(tag);
            return CultureInfo.GetCultureInfo(tag).Name;
        }
    }

    public static PowerPointCaptionSession FromTrack(TimedTextTrack track, PowerPointCaptionOptions options,
        IPowerPointCaptionTranslator? translator = null, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(track);
        return new(Input.Track, options, translator, clock, track);
    }

    public static PowerPointCaptionSession Manual(PowerPointCaptionOptions options,
        IPowerPointCaptionTranslator? translator = null, TimeProvider? clock = null) =>
        new(Input.Manual, options, translator, clock);

    public static PowerPointCaptionSession StartLive(IPowerPointCaptionProvider provider, PowerPointCaptionOptions options,
        IPowerPointCaptionTranslator? translator = null, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var session = new PowerPointCaptionSession(Input.Live, options, translator, clock);
        session._state = PowerPointCaptionState.Connecting;
        var request = session._source = new CancellationTokenSource();
        _ = Task.Run(() => session.ConsumeAsync(provider, request));
        return session;
    }

    public void Publish(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_state == PowerPointCaptionState.Stopped, this);
            if (_input != Input.Manual) throw new InvalidOperationException("当前字幕来自文件或实时服务。");
            string words = ValidateText(text, 4096);
            Display(words, words, final: true);
            _state = words.Length == 0 ? PowerPointCaptionState.Ready : PowerPointCaptionState.Showing;
        }
    }

    /// <summary>Read a view for the given show time. A local track supports pausing, rewinding and overlapping voices.</summary>
    public PowerPointCaptionFrame GetFrame(TimeSpan position = default)
    {
        if (position < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(position));
        lock (_gate)
        {
            if (_state == PowerPointCaptionState.Stopped)
                return new("", "", Options.Position, _state, PowerPointTranslationState.Off, TimeSpan.Zero);
            if (_track is not null)
            {
                int index = Array.BinarySearch(_boundaries, position);
                int region = index >= 0 ? index + 1 : ~index;
                if (_region != region)
                {
                    _region = region;
                    var cues = _track.At(position);
                    var text = string.Join('\n', cues.Select(cue => Label(cue.Speaker, cue.Text)));
                    string words = string.Join('\n', cues.Select(cue => cue.Text));
                    Display(text, words, final: true);
                    _state = position >= _track.Duration ? PowerPointCaptionState.Completed :
                        cues.IsEmpty ? PowerPointCaptionState.Ready : PowerPointCaptionState.Showing;
                }
            }
            var state = _state;
            var translation = _translationState;
            if (_input == Input.Live && _source is not null)
            {
                TimeSpan quiet = _clock.GetElapsedTime(_seen);
                if (quiet >= TimeSpan.FromSeconds(15))
                {
                    Disconnect();
                    state = _state;
                    translation = _translationState;
                }
                else
                {
                    if (_latency >= TimeSpan.FromSeconds(2) || quiet >= TimeSpan.FromSeconds(5))
                        state = PowerPointCaptionState.Delayed;
                    if (_text.Length > 0 && _clock.GetElapsedTime(_received) >= TimeSpan.FromSeconds(8))
                    {
                        Display("", "", final: true);
                        translation = _translationState;
                    }
                }
            }
            if (translation == PowerPointTranslationState.Waiting && _clock.GetElapsedTime(_requested) >= TimeSpan.FromSeconds(2))
                translation = PowerPointTranslationState.Delayed;
            return new(_text, _translated, Options.Position, state, translation, _latency);
        }
    }

    private sealed class Sink(PowerPointCaptionSession session) : IProgress<PowerPointCaptionMessage>
    {
        public void Report(PowerPointCaptionMessage message) => session.Receive(message);
    }

    private async Task ConsumeAsync(IPowerPointCaptionProvider provider, CancellationTokenSource request)
    {
        try
        {
            request.Token.ThrowIfCancellationRequested();
            await provider.StreamAsync(Options.SpokenLanguage, new Sink(this), request.Token)
                .WaitAsync(request.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // The presenter receives a neutral status. Provider errors can carry private details.
        }
        finally
        {
            lock (_gate)
            {
                if (_source == request) Disconnect();
            }
            request.Dispose();
        }
    }

    private void Receive(PowerPointCaptionMessage message)
    {
        lock (_gate)
        {
            if (_source is null) return;
            if (message is null || message.Sequence < 0 || message.Latency < TimeSpan.Zero || message.Latency > TimeSpan.FromDays(1))
            {
                Disconnect();
                return;
            }
            if (message.Text is not null && (message.Sequence < _sequence || message.Sequence == _sequence && _final)) return;
            _seen = _clock.GetTimestamp();
            _latency = message.Latency;
            _state = PowerPointCaptionState.Showing;
            if (message.Text is null) return;
            try
            {
                string words = ValidateText(message.Text, 4096);
                string speaker = ValidateText(message.Speaker, 128);
                if (speaker.Any(char.IsControl)) throw new InvalidDataException("讲者名称无效。");
                _sequence = message.Sequence;
                _final = message.Final;
                _received = _seen;
                Display(Label(speaker, words), words, _final);
            }
            catch (InvalidDataException) { Disconnect(); }
        }
    }

    private static string Label(string speaker, string text) =>
        text.Length == 0 || string.IsNullOrWhiteSpace(speaker) ? text : speaker + "　" + text;

    private static string ValidateText(string? value, int limit)
    {
        if (value is null || value.Length > limit) throw new InvalidDataException("字幕文本无效。");
        try { return XmlConvert.VerifyXmlChars(value).Trim(); }
        catch (XmlException error) { throw new InvalidDataException("字幕包含不可显示的字符。", error); }
    }

    private bool _wasFinal;
    private void Display(string text, string words, bool final)
    {
        if (_text == text && _words == words && _wasFinal == final) return;
        _wasFinal = final;
        _text = text;
        _words = words;
        _translated = "";
        _translationState = PowerPointTranslationState.Off;
        Cancel(ref _translation);
        if (words.Length == 0 || !final || Options.TranslationLanguage is not { } target) return;
        if (_translator is null || words.Length > 16_000)
        {
            _translationState = PowerPointTranslationState.Unavailable;
            return;
        }
        _translationState = PowerPointTranslationState.Waiting;
        _requested = _clock.GetTimestamp();
        var request = _translation = new CancellationTokenSource();
        _ = Task.Run(() => TranslateAsync(words, target, request));
    }

    private async Task TranslateAsync(string words, string target, CancellationTokenSource request)
    {
        string? result = null;
        try
        {
            request.Token.ThrowIfCancellationRequested();
            result = ValidateText(await _translator!.TranslateAsync(words, Options.SpokenLanguage, target, request.Token)
                .WaitAsync(TimeSpan.FromSeconds(12), request.Token).ConfigureAwait(false), 16_000);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { }
        finally
        {
            lock (_gate)
            {
                if (_translation == request)
                {
                    _translated = result ?? "";
                    _translationState = _translated.Length == 0 ? PowerPointTranslationState.Unavailable : PowerPointTranslationState.Ready;
                    Cancel(ref _translation);
                }
            }
            request.Dispose();
        }
    }

    private static void Cancel(ref CancellationTokenSource? pending)
    {
        var request = pending;
        pending = null;
        if (request is not null) _ = request.CancelAsync();
    }

    private void Disconnect()
    {
        Cancel(ref _source);
        Display("", "", final: true);
        _state = PowerPointCaptionState.Disconnected;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_state == PowerPointCaptionState.Stopped) return;
            Disconnect();
            _state = PowerPointCaptionState.Stopped;
        }
    }
}
