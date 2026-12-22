namespace Nagrywarka;

/// <summary>
/// 1.8.1: powtórka dźwięku – w pamięci ostatnie N sekund dźwięku komputera (cały komputer albo wybrana aplikacja, bez mikrofonu).
/// Skrót zapisuje je do MP3 (schowek, „Ostatnie nagrania”). Bufor jest wspólny z powtórką obrazu (AudioHub), istnieje tylko
/// w pamięci i znika po wyłączeniu albo zamknięciu programu. Bufor krótszy niż N (świeżo włączona) – zapisuje to, co jest.
/// </summary>
public sealed class SoundReplay : IDisposable
{
    private readonly AppSettings _settings;
    private AudioHub.Lease? _lease;
    private string _app = "";
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SoundReplay(AppSettings settings) => _settings = settings;

    public bool Running => _lease != null;
    public string? Error { get; private set; }

    private static double KeepFor(int seconds) => seconds + 2; // zapas na chwilę zapisu

    /// <summary>Włącza albo dostosowuje (długość, źródło) – bez utraty bufora, gdy zmienia się tylko długość.</summary>
    public void Apply()
    {
        _gate.Wait();
        try
        {
            if (!_settings.SoundReplayEnabled) { Release(); return; }
            var app = _settings.SystemAudioApp;
            if (_lease != null && string.Equals(app, _app, StringComparison.OrdinalIgnoreCase))
            {
                _lease.SetKeep(KeepFor(_settings.SoundReplaySeconds));
                return;
            }
            Release();
            try
            {
                _lease = AudioHub.AcquireSystem(app, KeepFor(_settings.SoundReplaySeconds), "powtórka dźwięku");
                _app = app;
                Error = null;
                Log.Write($"powtórka dźwięku: aktywna ({_settings.SoundReplaySeconds} s, {(app.Length == 0 ? "cały komputer" : "tylko " + app)})");
            }
            catch (Exception ex)
            {
                Error = ex.Message.Split('\n')[0];
                Log.Write("powtórka dźwięku: nie udało się uruchomić – " + ex.Message);
            }
        }
        finally { _gate.Release(); }
    }

    private void Release()
    {
        if (_lease == null) return;
        _lease.Dispose();
        _lease = null;
        Log.Write("powtórka dźwięku: wyłączona");
    }

    /// <summary>Ile sekund jest teraz w buforze (do opisu stanu i testów).</summary>
    public double BufferedSeconds
    {
        get
        {
            var ring = _lease?.Ring;
            if (ring?.FirstStart is not { } first) return 0;
            return Math.Min(_settings.SoundReplaySeconds, AudioHub.Clock.Elapsed.TotalSeconds - first);
        }
    }

    internal AudioRing? TestRing => _lease?.Ring;

    /// <summary>Zapisuje ostatnie N s do MP3 (bufor nagrywa dalej).</summary>
    public async Task<SoundExport.Result> SaveAsync()
    {
        string? session = null;
        try
        {
            int seconds = _settings.SoundReplaySeconds;
            var when = DateTime.Now;
            double len;
            string wav;
            // pod blokadą tylko skopiowanie z bufora (chwila); kodowanie MP3 już bez niej – włączanie / wyłączanie nie czeka
            await _gate.WaitAsync();
            try
            {
                if (_lease == null) throw new InvalidOperationException("Powtórka dźwięku jest wyłączona.");
                double t1 = AudioHub.Clock.Elapsed.TotalSeconds;
                var ring = _lease.Ring;
                if (ring.FirstStart is not { } first || t1 - first < 0.3)
                    throw new InvalidOperationException("Bufor dźwięku jest jeszcze pusty – spróbuj za chwilę.");
                double t0 = Math.Max(t1 - seconds, first);
                session = TempFiles.NewSession();
                wav = Path.Combine(session, "powtorka_dzwieku.wav");
                if (!ring.Export(wav, t0, t1)) throw new InvalidOperationException("Bufor dźwięku jest jeszcze pusty – spróbuj za chwilę.");
                len = t1 - t0;
            }
            finally { _gate.Release(); }
            Log.Write($"powtórka dźwięku: zapis {len:0.00} s (z {seconds} s)");
            return await SoundExport.ToMp3Async(new[] { (wav, 0.0) }, len, _settings, "Dzwiek", when);
        }
        finally { TempFiles.DeleteSession(session); }
    }

    public void Dispose()
    {
        _gate.Wait();
        try { Release(); }
        finally { _gate.Release(); }
    }
}
