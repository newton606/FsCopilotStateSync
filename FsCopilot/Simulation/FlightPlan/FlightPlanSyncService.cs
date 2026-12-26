namespace FsCopilot.Simulation.FlightPlan;

using Connection;
using Network;

/// <summary>
/// Synchronizes imported SimBrief OFPs and route files (.rte/.wx for PMDG 777, .pln via SimConnect
/// for stock/WT avionics, and shared OFP/SimBrief ID briefing for Fenix A320 &amp; iniBuilds A350)
/// from Master to all connected Slaves (including automatic push on late join).
/// </summary>
public sealed class FlightPlanSyncService : IDisposable
{
    private readonly ISimClient _sim;
    private readonly INetwork _net;
    private readonly MasterSwitch _masterSwitch;
    private readonly ISimBriefFetcher _fetcher;
    private readonly FlightPlanDeployer _deployer;
    private readonly CompositeDisposable _d = new();
    private readonly BehaviorSubject<FlightPlanSyncStatus> _status = new(FlightPlanSyncStatus.Empty);
    private readonly Lock _gate = new();

    private readonly HashSet<string> _knownPeers = new(StringComparer.Ordinal);
    private string _currentAircraft = string.Empty;
    private SharedFlightPlanPacket? _activePlan;
    private bool _hasConnectedPeers;

    public IObservable<FlightPlanSyncStatus> Status => _status.AsObservable();
    public FlightPlanSyncStatus CurrentStatus => _status.Value;
    public SharedFlightPlanPacket? ActivePlan { get { lock (_gate) return _activePlan; } }

    public FlightPlanSyncService(
        ISimClient sim,
        INetwork net,
        MasterSwitch masterSwitch,
        ISimBriefFetcher fetcher,
        FlightPlanDeployer deployer)
    {
        _sim = sim;
        _net = net;
        _masterSwitch = masterSwitch;
        _fetcher = fetcher;
        _deployer = deployer;

        _net.RegisterPacket<SharedFlightPlanPacket, SharedFlightPlanPacket.Codec>();
        _net.RegisterPacket<SharedFlightPlanRequestPacket, SharedFlightPlanRequestPacket.Codec>();

        _d.Add(_sim.Aircraft.Subscribe(a => { lock (_gate) _currentAircraft = a; }));
        _d.Add(_net.Peers.Subscribe(OnPeersChanged));
        _d.Add(_net.Stream<SharedFlightPlanPacket>().Subscribe(OnRemotePlanReceived));
        _d.Add(_net.Stream<SharedFlightPlanRequestPacket>().Subscribe(OnRemotePlanRequest));
    }

    public void Dispose()
    {
        _d.Dispose();
        _status.OnCompleted();
        _status.Dispose();
    }

    /// <summary>
    /// Fetches Master's latest SimBrief OFP, deploys route files locally, and broadcasts to all peers.
    /// </summary>
    public async Task<bool> FetchAndSyncSimBriefAsync(string userOrPilotId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userOrPilotId)) return false;

        _status.OnNext(CurrentStatus with { IsFetching = true, Note = $"Fetching SimBrief OFP for '{userOrPilotId.Trim()}'..." });

        var plan = await _fetcher.FetchAsync(userOrPilotId, ct).ConfigureAwait(false);
        if (plan is null)
        {
            _status.OnNext(CurrentStatus with
            {
                IsFetching = false,
                Note = $"Could not fetch SimBrief OFP for '{userOrPilotId.Trim()}'"
            });
            return false;
        }

        string aircraft;
        bool hasPeers;
        lock (_gate)
        {
            _activePlan = plan;
            aircraft = _currentAircraft;
            hasPeers = _hasConnectedPeers;
        }

        var deploy = _deployer.Deploy(plan, _sim, aircraft);

        if (hasPeers)
            _net.SendAll(plan, unreliable: false);

        PublishPlanStatus(plan, deploy, isLocalHost: true);
        return true;
    }

    public void RequestPlanFromMaster()
    {
        if (_masterSwitch.IsMaster) return;
        _net.SendAll(new SharedFlightPlanRequestPacket("slave"), unreliable: false);
    }

    private void OnPeersChanged(ICollection<Peer> peers)
    {
        var hasNewPeer = false;
        SharedFlightPlanPacket? toPush = null;

        lock (_gate)
        {
            var ids = peers.Select(p => p.PeerId).ToHashSet(StringComparer.Ordinal);
            foreach (var id in ids)
            {
                if (_knownPeers.Add(id)) hasNewPeer = true;
            }

            _knownPeers.RemoveWhere(id => !ids.Contains(id));
            _hasConnectedPeers = _knownPeers.Count > 0;

            if (hasNewPeer && _masterSwitch.IsMaster && _activePlan is not null)
                toPush = _activePlan;
        }

        if (toPush is not null)
        {
            Log.Information("[FlightPlan] Pushing active OFP {Origin}->{Dest} to newly joined peer",
                toPush.OriginIcao, toPush.DestinationIcao);
            _net.SendAll(toPush, unreliable: false);
        }
    }

    private void OnRemotePlanRequest(SharedFlightPlanRequestPacket _)
    {
        if (!_masterSwitch.IsMaster) return;

        SharedFlightPlanPacket? plan;
        lock (_gate) plan = _activePlan;
        if (plan is not null)
            _net.SendAll(plan, unreliable: false);
    }

    private void OnRemotePlanReceived(SharedFlightPlanPacket plan)
    {
        if (_masterSwitch.IsMaster) return;

        string aircraft;
        lock (_gate)
        {
            _activePlan = plan;
            aircraft = _currentAircraft;
        }

        Log.Information("[FlightPlan] Received shared OFP {Origin}->{Dest} (CO RTE {CoRoute}, SimBrief {User})",
            plan.OriginIcao, plan.DestinationIcao, plan.CoRouteName, plan.SimBriefUser);

        var deploy = _deployer.Deploy(plan, _sim, aircraft);
        PublishPlanStatus(plan, deploy, isLocalHost: false);
    }

    private void PublishPlanStatus(SharedFlightPlanPacket plan, FlightPlanDeploymentResult deploy, bool isLocalHost)
    {
        var fl = plan.CruiseAltitudeFt >= 10000
            ? $"FL{plan.CruiseAltitudeFt / 100:000}"
            : $"{plan.CruiseAltitudeFt}ft";

        var summary = $"{plan.OriginIcao} → {plan.DestinationIcao} | {fl} | CI {plan.CostIndex} | {plan.PassengerCount} PAX | CO RTE {plan.CoRouteName}";

        var notes = new List<string>();
        if (deploy.PmdgRteWritten && deploy.PmdgFoldersUpdated > 0)
            notes.Add($"Saved {plan.CoRouteName}.rte to PMDG 777 ({deploy.PmdgFoldersUpdated})");
        else if (deploy.PmdgFoldersUpdated > 0)
            notes.Add($"Saved {plan.OriginIcao}{plan.DestinationIcao}.wx to PMDG 777 ({deploy.PmdgFoldersUpdated})");
        if (deploy.IniA350FplWritten)
            notes.Add($"Saved {plan.CoRouteName}_INA.fpl to iniBuilds A350");
        if (deploy.LoadedViaSimConnect)
            notes.Add("Loaded .pln into MSFS");
        if (!isLocalHost && !string.IsNullOrWhiteSpace(plan.SimBriefUser))
            notes.Add($"Master SimBrief: {plan.SimBriefUser}");

        var noteText = notes.Count > 0
            ? string.Join(" • ", notes)
            : isLocalHost ? "Synced OFP to connected peers" : "Synced OFP from Master";

        _status.OnNext(new FlightPlanSyncStatus(
            HasPlan: true,
            IsFetching: false,
            Summary: summary,
            SimBriefUser: plan.SimBriefUser,
            Route: plan.Route,
            CoRouteName: plan.CoRouteName,
            PmdgRteSaved: deploy.PmdgRteWritten && deploy.PmdgFoldersUpdated > 0,
            MsfsPlnLoaded: deploy.LoadedViaSimConnect,
            Note: noteText));
    }
}
