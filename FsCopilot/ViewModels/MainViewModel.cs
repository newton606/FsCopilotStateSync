namespace FsCopilot.ViewModels;

using System.Collections.ObjectModel;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using Connection;
using Network;
using ReactiveUI;
using Simulation;
using Simulation.Gsx;
using Simulation.IniBuilds;
using Simulation.Pmdg;

public class MainViewModel : ReactiveObject, IDisposable
{
    private readonly CompositeDisposable _d = new();

    private string _aircraft = string.Empty;
    private string _connectionCode = string.Empty;
    private bool _isBusy;
    private bool _connected;
    private bool _showTakeControl;
    private bool _newProfileAvailable;
    private string _stateSyncText = string.Empty;
    private string _gsxStatusText = string.Empty;
    private bool _gsxRequiresApproval;
    private string _gsxMismatchWarningText = string.Empty;
    private string _avionicsStatusText = string.Empty;
    private bool _showPmdg777Options;
    private string _pmdg777OptionsText = string.Empty;
    private string _pmdg777OptionsActionText = "Enable";
    private bool _pmdg777AllEnabled;
    private ViewErrors _errors = ViewErrors.None;

    private string Aircraft
    {
        set
        {
            _aircraft = value;
            this.RaisePropertyChanged(nameof(ErrorMessage));
        }
    }

    private ViewErrors Errors
    {
        get => _errors;
        set
        {
            _errors = value;
            this.RaisePropertyChanged(nameof(ErrorMessage));
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        set => this.RaiseAndSetIfChanged(ref _isBusy, value);
    }

    public bool Connected
    {
        get => _connected;
        set => this.RaiseAndSetIfChanged(ref _connected, value);
    }

    public bool ShowTakeControl
    {
        get => _showTakeControl;
        set => this.RaiseAndSetIfChanged(ref _showTakeControl, value);
    }

    public string ConnectionCode
    {
        get => _connectionCode;
        set => this.RaiseAndSetIfChanged(ref _connectionCode, value);
    }

    public bool NewProfileAvailable
    {
        get => _newProfileAvailable;
        set => this.RaiseAndSetIfChanged(ref _newProfileAvailable, value);
    }

    public string StateSyncText
    {
        get => _stateSyncText;
        set => this.RaiseAndSetIfChanged(ref _stateSyncText, value);
    }

    public string GsxStatusText
    {
        get => _gsxStatusText;
        set => this.RaiseAndSetIfChanged(ref _gsxStatusText, value);
    }

    public bool GsxRequiresApproval
    {
        get => _gsxRequiresApproval;
        set => this.RaiseAndSetIfChanged(ref _gsxRequiresApproval, value);
    }

    public string GsxMismatchWarningText
    {
        get => _gsxMismatchWarningText;
        set => this.RaiseAndSetIfChanged(ref _gsxMismatchWarningText, value);
    }

    public string AvionicsStatusText
    {
        get => _avionicsStatusText;
        set => this.RaiseAndSetIfChanged(ref _avionicsStatusText, value);
    }

    public bool ShowPmdg777Options
    {
        get => _showPmdg777Options;
        set => this.RaiseAndSetIfChanged(ref _showPmdg777Options, value);
    }

    public string Pmdg777OptionsText
    {
        get => _pmdg777OptionsText;
        set => this.RaiseAndSetIfChanged(ref _pmdg777OptionsText, value);
    }

    public string Pmdg777OptionsActionText
    {
        get => _pmdg777OptionsActionText;
        set => this.RaiseAndSetIfChanged(ref _pmdg777OptionsActionText, value);
    }

    public bool ShowResync => Connected && ShowTakeControl;

    public string PeerId { get; init; }
    public string ClientName { get; init; }

    public string Version => App.Version;
    public string ErrorMessage =>
        _errors.HasFlag(ViewErrors.Failed) ? "Failed to connect." :
        _errors.HasFlag(ViewErrors.NotRunning) ? "Microsoft Flight Simulator is not running!" :
        _errors.HasFlag(ViewErrors.NotLoadedBridge) ? "Bridge package is not loaded. Check your Community folder." :
        _errors.HasFlag(ViewErrors.BridgeMismatch) ? "Bridge version mismatch. Update Community package." :
        _errors.HasFlag(ViewErrors.NotSupported) ? $"No profile available for the {_aircraft}." :
        _errors.HasFlag(ViewErrors.Rejected) ? "Both sides must use the same FS Copilot version." :
        _errors.HasFlag(ViewErrors.Conflict) ? "Conflict detected with YourControls package." :
        string.Empty;

    public ObservableCollection<Connection> Connections { get; set; } = [];
    public ReactiveCommand<Unit, Unit> JoinCommand { get; }
    public ReactiveCommand<Unit, Unit> LeaveCommand { get; }
    public ReactiveCommand<Unit, Unit> TakeControlCommand { get; }
    public ReactiveCommand<Unit, Unit> DownloadProfileCommand { get; }
    public ReactiveCommand<Unit, Unit> ResyncCommand { get; }
    public ReactiveCommand<Unit, Unit> AcceptGsxVersionMismatchCommand { get; }
    public ReactiveCommand<Unit, Unit> RecheckGsxVersionCommand { get; }
    public ReactiveCommand<Unit, Unit> TogglePmdg777OptionsCommand { get; }

    public MainViewModel(string peerId,
        string name,
        INetwork net,
        SimClient sim,
        MasterSwitch masterSwitch,
        Coordinator coordinator,
        GsxSyncService gsxSync,
        PmdgAvionicsSyncService pmdgSync,
        PmdgOptionsManager pmdgOptions,
        IniA350SyncService iniA350Sync,
        Updater updater)
    {
        ClientName = name;
        PeerId = peerId;

        sim.Aircraft
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(aircraft => Aircraft = aircraft)
            .DisposeWith(_d);

        var definitions = new BehaviorSubject<Definitions?>(null);
       sim.Aircraft
            .Select(Definitions.Load)
            .Subscribe(defs => definitions.OnNext(defs))
            .DisposeWith(_d);

        definitions.Subscribe(defs => Errors = defs is { Count: 0 }
                ? _errors | ViewErrors.NotSupported
                : _errors & ~ViewErrors.NotSupported).DisposeWith(_d);

        definitions
            .Where(defs => defs != null)
            .Subscribe(defs => coordinator.Load(defs!))
            .DisposeWith(_d);

        definitions
            .Where(defs => defs != null)
            .SelectMany(defs => Observable.FromAsync(ct => updater.Check(defs!.Name, ct))
                .Select(updatedAt => updatedAt != null && updatedAt > defs!.UpdatedAt))
            .Subscribe(updateAvailable => NewProfileAvailable =  updateAvailable).DisposeWith(_d);

        sim.Connected
            .Sample(TimeSpan.FromMilliseconds(250))
            .Select(connected => !connected)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(notRunning => Errors = notRunning
                ? _errors | ViewErrors.NotRunning
                : _errors & ~ViewErrors.NotRunning)
            .DisposeWith(_d);

        sim.WasmReady
            .Sample(TimeSpan.FromMilliseconds(250))
            .Select(connected => !connected)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(notLoaded => Errors = notLoaded
                ? _errors | ViewErrors.NotLoadedBridge
                : _errors & ~ViewErrors.NotLoadedBridge)
            .DisposeWith(_d);

        sim.WasmVersionMismatch
            .Sample(TimeSpan.FromMilliseconds(250))
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(notLoaded => Errors = notLoaded
                ? _errors | ViewErrors.BridgeMismatch
                : _errors & ~ViewErrors.BridgeMismatch)
            .DisposeWith(_d);

        sim.Conflict
            .Sample(TimeSpan.FromMilliseconds(250))
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(conflict => Errors = conflict
                ? _errors | ViewErrors.Conflict
                : _errors & ~ViewErrors.Conflict)
            .DisposeWith(_d);

        net.Peers
            .Sample(TimeSpan.FromMilliseconds(250))
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(peers =>
            {
                var i = 0;
                Connections.Clear();
                foreach (var peer in peers) Connections.Add(new(
                    PeerId: peer.PeerId,
                    Name: string.IsNullOrWhiteSpace(peer.Name) ? "Unknown" : peer.Name,
                    Ping: peer.Ping,
                    IsDirect: peer.Transport == Peer.TransportKind.Direct,
                    HasSeparatorAfter: i++ < peers.Count - 1
                ));
                Connected = Connections.Any();
                this.RaisePropertyChanged(nameof(ShowResync));
            })
            .DisposeWith(_d);

        net.Peers
            .Select(p => p.Count)
            .DistinctUntilChanged()
            .Scan(
                seed: (Prev: 0, Curr: 0),
                accumulator: (state, curr) => (Prev: state.Curr, Curr: curr))
            .Subscribe(x =>
            {
                if (x.Curr > x.Prev) UiSounds.Play("connect");
                else if (x.Curr < x.Prev) UiSounds.Play("disconnect");
            })
            .DisposeWith(_d);

        masterSwitch.Master
            .Sample(TimeSpan.FromMilliseconds(250))
            .Select(isMaster => !isMaster)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(isSlave =>
            {
                ShowTakeControl = isSlave;
                this.RaisePropertyChanged(nameof(ShowResync));
            })
            .DisposeWith(_d);

        coordinator.SyncStatus
            .Sample(TimeSpan.FromMilliseconds(250))
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(s =>
            {
                if (s.TrackedVariables == 0)
                {
                    StateSyncText = string.Empty;
                    return;
                }

                StateSyncText = s.PendingVerifications > 0
                    ? $"State sync: Converging ({s.PendingVerifications})..."
                    : s.IsInSync
                        ? $"State sync: In sync ({s.TrackedVariables} vars)"
                        : $"State sync: Resyncing ({s.TrackedVariables} vars)";
            })
            .DisposeWith(_d);

        gsxSync.Status
            .Sample(TimeSpan.FromMilliseconds(250))
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(g =>
            {
                GsxRequiresApproval = g.RequiresVersionApproval;
                GsxMismatchWarningText = g.RequiresVersionApproval
                    ? $"GSX version mismatch (You: v{g.LocalVersion}, Partner: v{g.RemoteVersion}). Accepting may cause menu/profile issues."
                    : string.Empty;

                GsxStatusText = g.IsActive
                    ? g.VersionMismatchAccepted
                        ? $"GSX Sync Active (mismatch accepted: v{g.LocalVersion} vs v{g.RemoteVersion})"
                        : string.IsNullOrWhiteSpace(g.LastAction)
                            ? "GSX Sync Active"
                            : $"GSX Sync Active — {g.LastAction}"
                    : g.RequiresVersionApproval
                        ? "GSX Sync paused (version mismatch — review below)"
                        : g.LocalAvailable && Connected
                            ? "GSX detected locally (partner has no GSX)"
                            : string.Empty;
            })
            .DisposeWith(_d);

        Observable.CombineLatest(
                pmdgSync.Status,
                iniA350Sync.Status,
                (p, a) => (Pmdg: p, A350: a))
            .Sample(TimeSpan.FromMilliseconds(250))
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(pair =>
            {
                if (pair.Pmdg.IsPmdg777Active)
                {
                    AvionicsStatusText = !string.IsNullOrWhiteSpace(pair.Pmdg.MismatchSummary)
                        ? $"PMDG 777: {pair.Pmdg.MismatchSummary}"
                        : pair.Pmdg.LocalCduBroadcastDetected
                            ? "PMDG 777 CDU/ECL: Verified in sync"
                            : "PMDG 777: Enable SDK flags below & reload 777";
                    return;
                }

                if (pair.A350.IsA350Active)
                {
                    AvionicsStatusText = !string.IsNullOrWhiteSpace(pair.A350.MismatchSummary)
                        ? $"iniBuilds A350: {pair.A350.MismatchSummary}"
                        : "iniBuilds A350 FCU/ECAM: Verified in sync";
                    return;
                }

                AvionicsStatusText = string.Empty;
            })
            .DisposeWith(_d);

        RefreshPmdgOptionsUi(pmdgOptions.GetStatus(), justToggled: false);

        JoinCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            if (IsBusy) return;
            if (ConnectionCode.Length != 8) return;

            Errors &= ~ViewErrors.Failed;
            IsBusy = true;
            ConnectionResult result;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));

                masterSwitch.Join();
                result = await net.Connect(ConnectionCode, cts.Token);
            }
            finally
            {
                IsBusy = false;;
            }

            if (result == ConnectionResult.Failed)
            {
                Errors |= ViewErrors.Failed;
                _ = Task.Delay(TimeSpan.FromSeconds(5)).ContinueWith(_ => Errors &= ~ViewErrors.Failed);
            }
            else if (result == ConnectionResult.Rejected)
            {
                Errors |= ViewErrors.Rejected;
                _ = Task.Delay(TimeSpan.FromSeconds(5)).ContinueWith(_ => Errors &= ~ViewErrors.Rejected);
            }
        });

        LeaveCommand = ReactiveCommand.Create(() =>
        {
            net.Disconnect();
            masterSwitch.TakeControl();
        });

        TakeControlCommand = ReactiveCommand.Create(masterSwitch.TakeControl);

        DownloadProfileCommand = ReactiveCommand.CreateFromTask(async ct =>
        {
            if (definitions.Value == null) return;
            var cfg = await updater.Download(definitions.Value.Name, ct);
            if (cfg == null) return;
            var defs = Definitions.Save(definitions.Value.Name, cfg);
            definitions.OnNext(defs);
        });

        ResyncCommand = ReactiveCommand.Create(() => coordinator.RequestFullSync(force: true));
        AcceptGsxVersionMismatchCommand = ReactiveCommand.Create(gsxSync.AcceptVersionMismatch);
        RecheckGsxVersionCommand = ReactiveCommand.Create(gsxSync.RecheckVersion);
        TogglePmdg777OptionsCommand = ReactiveCommand.Create(() =>
        {
            var status = pmdgOptions.SetAllBroadcastFlags(!_pmdg777AllEnabled);
            RefreshPmdgOptionsUi(status, justToggled: true);
        });
    }

    private void RefreshPmdgOptionsUi(PmdgOptionsStatus status, bool justToggled)
    {
        ShowPmdg777Options = status.IsFound;
        _pmdg777AllEnabled = status.AllEnabled;
        Pmdg777OptionsActionText = status.AllEnabled ? "Disable" : "Enable";

        if (!status.IsFound)
        {
            Pmdg777OptionsText = string.Empty;
            return;
        }

        var suffix = status.FoundCount > 1 ? $" ({status.EnabledCount}/{status.FoundCount} variants)" : string.Empty;
        var reloadHint = justToggled ? " — reload 777 in MSFS" : string.Empty;
        Pmdg777OptionsText = status.AllEnabled
            ? $"PMDG 777 SDK flags: Enabled{suffix}{reloadHint}"
            : $"PMDG 777 SDK flags: Disabled{suffix}{reloadHint}";
    }

    public void Dispose() => _d.Dispose();

    [Flags]
    private enum ViewErrors : byte
    {
        None            = 0b_0000_0000,
        Failed          = 0b_0000_0001,
        NotRunning      = 0b_0000_0010,
        NotSupported    = 0b_0000_0100,
        Rejected        = 0b_0000_1000,
        Conflict        = 0b_0001_0000,
        NotLoadedBridge = 0b_0010_0000,
        BridgeMismatch  = 0b_0100_0000
    }

    public record Connection(string PeerId, string Name, int Ping, bool IsDirect, bool HasSeparatorAfter)
    {
        public int QualityLevel
        {
            get
            {
                if (Ping > 800) return 5;
                if (Ping > 400) return 4;
                if (Ping > 200) return 3;
                if (Ping > 100) return 2;
                return 1;
            }
        }
    }
}
