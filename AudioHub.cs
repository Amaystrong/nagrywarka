using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace Nagrywarka;

/// <summary>Bufor dźwięku, z którego ktoś korzysta: wspólny (AudioHub.Lease) albo własny (OwnedRing). Dispose = koniec korzystania.</summary>
internal interface IRingHolder : IDisposable
{
    AudioRing Ring { get; }
    string Kind { get; }
}

/// <summary>Własny bufor (np. mikrofon powtórki) – Dispose zamyka przechwytywanie.</summary>
internal sealed class OwnedRing : IRingHolder
{
    public OwnedRing(AudioRing ring) => Ring = ring;
    public AudioRing Ring { get; }
    public string Kind => Ring.Kind;
    public void Dispose() => Ring.Dispose();
}

/// <summary>
/// 1.8.1: wspólny bufor dźwięku komputera. Powtórka (obraz) i powtórka dźwięku korzystają z jednego przechwytywania WASAPI,
/// gdy działają razem; bufor trzyma najdłuższy z żądanych czasów i znika, gdy nikt go już nie używa.
/// Zmiana domyślnego głośnika (np. podłączone słuchawki) – „cały komputer” przechwytywany jest od nowa z nowego urządzenia
/// (dźwięk aplikacji sam idzie za domyślnym urządzeniem).
/// Jeden zegar dla całego programu – czasy w buforach dźwięku i w powtórce obrazu są porównywalne.
/// </summary>
internal static class AudioHub
{
    public static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly object Gate = new();
    private static readonly List<Shared> Rings = new();

    /// <summary>Tylko testy: sztuczne źródła zamiast prawdziwego dźwięku komputera / mikrofonu.</summary>
    internal static Func<Stopwatch, double, string, AudioRing>? TestSystemFactory;
    internal static Func<Stopwatch, double, AudioRing>? TestMicFactory;

    internal sealed class Shared
    {
        public required string App;
        public required AudioRing Ring;
        public readonly List<Lease> Leases = new();
    }

    public sealed class Lease : IRingHolder
    {
        internal Shared Owner = null!;
        internal double KeepSeconds;
        internal string Who = "";
        private bool _released;
        public AudioRing Ring { get { lock (Gate) return Owner.Ring; } }
        public string Kind => AudioTracks.System;

        /// <summary>Zmiana długości bez utraty tego, co już jest w buforze.</summary>
        public void SetKeep(double seconds)
        {
            lock (Gate)
            {
                KeepSeconds = seconds;
                Owner.Ring.SetKeep(Owner.Leases.Max(l => l.KeepSeconds));
            }
        }

        public void Dispose()
        {
            lock (Gate)
            {
                if (_released) return;
                _released = true;
                Owner.Leases.Remove(this);
                if (Owner.Leases.Count == 0)
                {
                    Rings.Remove(Owner);
                    Owner.Ring.Dispose();
                    Log.Write($"dźwięk komputera: bufor zamknięty ({Who})");
                    ReturnMemory();
                }
                else Owner.Ring.SetKeep(Owner.Leases.Max(l => l.KeepSeconds));
            }
        }
    }

    /// <summary>Duża tablica bufora (do ~60 MB) wraca do systemu od razu, a nie przy kolejnym sprzątaniu pamięci.</summary>
    private static void ReturnMemory() => _ = Task.Run(() =>
    {
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    });

    /// <summary>Liczba otwartych przechwytywań dźwięku komputera (pomiary, testy).</summary>
    internal static int OpenCount { get { lock (Gate) return Rings.Count; } }

    /// <summary>Dźwięk komputera (cały albo jednej aplikacji) trzymany przez co najmniej <paramref name="keep"/> s.</summary>
    public static Lease AcquireSystem(string app, double keep, string who)
    {
        lock (Gate)
        {
            var sh = Rings.FirstOrDefault(r => string.Equals(r.App, app, StringComparison.OrdinalIgnoreCase));
            if (sh == null)
            {
                var ring = Create(app, keep);
                ring.Start();
                sh = new Shared { App = app, Ring = ring };
                Watch(sh);
                Rings.Add(sh);
                EnsureDeviceWatch();
                Log.Write($"dźwięk komputera: bufor otwarty ({(app.Length == 0 ? "cały komputer" : app)}, {who})");
            }
            else Log.Write($"dźwięk komputera: wspólny bufor ({who})");
            var lease = new Lease { Owner = sh, KeepSeconds = keep, Who = who };
            sh.Leases.Add(lease);
            sh.Ring.SetKeep(sh.Leases.Max(l => l.KeepSeconds));
            return lease;
        }
    }

    private static AudioRing Create(string app, double keep) =>
        TestSystemFactory?.Invoke(Clock, keep, app) ?? AudioRing.SystemAudioFor(Clock, keep, app);

    private static void Watch(Shared sh) =>
        sh.Ring.Stopped += ex =>
        {
            Log.Write("dźwięk komputera: przechwytywanie zatrzymane" + (ex != null ? " – " + ex.Message : "") + " – od nowa");
            _ = Task.Run(async () => { await Task.Delay(1000); Recreate(sh); });
        };

    /// <summary>Nowe przechwytywanie w miejsce starego (te same osoby korzystające; dotychczasowy bufor przepada).</summary>
    private static void Recreate(Shared sh)
    {
        lock (Gate)
        {
            if (!Rings.Contains(sh)) return;
            AudioRing? ring = null;
            try
            {
                ring = Create(sh.App, sh.Leases.Max(l => l.KeepSeconds));
                ring.Start();
            }
            catch (Exception ex)
            {
                ring?.Dispose();
                Log.Write("dźwięk komputera: nie udało się uruchomić ponownie – " + ex.Message);
                return;
            }
            var old = sh.Ring;
            sh.Ring = ring;
            Watch(sh);
            old.Dispose();
        }
    }

    // ---------- zmiana domyślnego głośnika ----------

    private static MMDeviceEnumerator? _enumerator;
    private static DeviceWatch? _watch;
    private static CancellationTokenSource? _debounce;

    private static void EnsureDeviceWatch()
    {
        if (_watch != null || TestSystemFactory != null) return;
        try
        {
            _enumerator = new MMDeviceEnumerator();
            _watch = new DeviceWatch();
            _enumerator.RegisterEndpointNotificationCallback(_watch);
        }
        catch (Exception ex) { Log.Write("dźwięk komputera: brak powiadomień o urządzeniach – " + ex.Message); }
    }

    private static void DefaultOutputChanged()
    {
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _debounce, cts)?.Cancel();
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(1000, cts.Token); } catch { return; }
            List<Shared> whole;
            lock (Gate) whole = Rings.Where(r => r.App.Length == 0).ToList();
            foreach (var sh in whole)
            {
                Log.Write("dźwięk komputera: zmiana domyślnego głośnika – przechwytywanie od nowa");
                Recreate(sh);
            }
        });
    }

    private sealed class DeviceWatch : IMMNotificationClient
    {
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (flow == DataFlow.Render && role == Role.Multimedia) DefaultOutputChanged();
        }
        public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
        public void OnDeviceAdded(string pwstrDeviceId) { }
        public void OnDeviceRemoved(string deviceId) { }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }
}
