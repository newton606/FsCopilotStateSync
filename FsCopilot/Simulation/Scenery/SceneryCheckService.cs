namespace FsCopilot.Simulation.Scenery;

using FlightPlan;
using Network;

public enum SceneryMatchState : byte
{
    Match = 0,
    VersionMismatch = 1,
    AddonMismatch = 2
}

public sealed record AirportSceneryComparison(
    string Icao,
    string Role,
    AirportSceneryEntry Local,
    AirportSceneryEntry Remote,
    SceneryMatchState State);

public sealed record SceneryCheckStatus(
    bool HasComparison,
    bool AllMatched,
    bool HasDiscrepancy,
    bool DiscrepancyAccepted,
    bool RequiresReview,
    string Summary,
    string WarningDetails,
    AirportSceneryComparison[] Airports)
{
    public static readonly SceneryCheckStatus Empty = new(
        false, true, false, false, false, string.Empty, string.Empty, []);
}

/// <summary>
/// Compares installed departure &amp; arrival airport sceneries across connected peers whenever a
/// flight plan is imported/synced via FlightPlanSyncService, surfacing mismatches and allowing
/// pilots to review and explicitly accept discrepancies.
/// </summary>
public sealed class SceneryCheckService : IDisposable
{
    private readonly INetwork _net;
    private readonly FlightPlanSyncService _flightPlanSync;
    private readonly ISceneryScanner _scanner;
    private readonly string _localPeerId;
    private readonly CompositeDisposable _d = new();
    private readonly BehaviorSubject<SceneryCheckStatus> _status = new(SceneryCheckStatus.Empty);
    private readonly Lock _gate = new();

    private readonly HashSet<string> _connectedPeerIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SceneryInventoryPacket> _remoteInventories = new(StringComparer.Ordinal);

    private string _currentOfpKey = string.Empty;
    private (string Icao, string Role)[] _currentAirports = [];
    private AirportSceneryEntry[] _localEntries = [];
    private bool _discrepancyAccepted;
    private string? _acceptedKey;

    public IObservable<SceneryCheckStatus> Status => _status.AsObservable();
    public SceneryCheckStatus CurrentStatus => _status.Value;

    public SceneryCheckService(
        INetwork net,
        FlightPlanSyncService flightPlanSync,
        ISceneryScanner scanner,
        string localPeerId)
    {
        _net = net;
        _flightPlanSync = flightPlanSync;
        _scanner = scanner;
        _localPeerId = localPeerId;

        _net.RegisterPacket<SceneryInventoryPacket, SceneryInventoryPacket.Codec>();

        _d.Add(_net.Peers.Subscribe(OnPeersChanged));
        _d.Add(_net.Stream<SceneryInventoryPacket>().Subscribe(OnRemoteInventory));
        _d.Add(_flightPlanSync.Status.Subscribe(_ => OnFlightPlanChanged()));
    }

    public void Dispose()
    {
        _d.Dispose();
        _status.OnCompleted();
        _status.Dispose();
    }

    public void AcceptDiscrepancies()
    {
        lock (_gate)
        {
            if (string.IsNullOrEmpty(_currentOfpKey)) return;
            _discrepancyAccepted = true;
            _acceptedKey = BuildCurrentComparisonKeyLocked();
        }

        Log.Information("[Scenery] User accepted airport scenery discrepancies for OFP {Key}", _currentOfpKey);
        PublishStatus();
    }

    public void RecheckScenery()
    {
        (string Icao, string Role)[] airports;
        string ofpKey;
        lock (_gate)
        {
            airports = _currentAirports;
            ofpKey = _currentOfpKey;
        }

        if (airports.Length == 0 || string.IsNullOrEmpty(ofpKey)) return;

        var scanned = _scanner.ScanAirports(airports.Select(a => a.Icao));
        lock (_gate)
        {
            _localEntries = scanned;
            _discrepancyAccepted = false;
            _acceptedKey = null;
        }

        BroadcastLocalInventory(requestReply: true);
        PublishStatus();
    }

    private void OnFlightPlanChanged()
    {
        var plan = _flightPlanSync.ActivePlan;
        if (plan is null) return;

        var ofpKey = $"{plan.OfpId}|{plan.OriginIcao}|{plan.DestinationIcao}|{plan.AlternateIcao}";
        var airports = new List<(string Icao, string Role)>
        {
            (plan.OriginIcao, "DEP"),
            (plan.DestinationIcao, "ARR")
        };
        if (!string.IsNullOrWhiteSpace(plan.AlternateIcao) &&
            !string.Equals(plan.AlternateIcao, plan.DestinationIcao, StringComparison.OrdinalIgnoreCase))
        {
            airports.Add((plan.AlternateIcao, "ALT"));
        }

        bool changed;
        lock (_gate)
        {
            changed = !string.Equals(_currentOfpKey, ofpKey, StringComparison.Ordinal);
            if (!changed) return;

            _currentOfpKey = ofpKey;
            _currentAirports = airports.ToArray();
            _remoteInventories.Clear();
            _discrepancyAccepted = false;
            _acceptedKey = null;
        }

        var scanned = _scanner.ScanAirports(airports.Select(a => a.Icao));
        lock (_gate) _localEntries = scanned;

        BroadcastLocalInventory(requestReply: true);
        PublishStatus();
    }

    private void OnPeersChanged(ICollection<Peer> peers)
    {
        var hasNewPeer = false;
        lock (_gate)
        {
            var ids = peers.Select(p => p.PeerId).ToHashSet(StringComparer.Ordinal);
            foreach (var id in ids)
            {
                if (_connectedPeerIds.Add(id)) hasNewPeer = true;
            }

            foreach (var removed in _connectedPeerIds.Where(id => !ids.Contains(id)).ToArray())
            {
                _connectedPeerIds.Remove(removed);
                _remoteInventories.Remove(removed);
            }

            if (_connectedPeerIds.Count == 0)
            {
                _discrepancyAccepted = false;
                _acceptedKey = null;
            }
        }

        if (hasNewPeer)
            BroadcastLocalInventory(requestReply: true);

        PublishStatus();
    }

    private void BroadcastLocalInventory(bool requestReply)
    {
        SceneryInventoryPacket? pkt = null;
        lock (_gate)
        {
            if (_connectedPeerIds.Count == 0 || string.IsNullOrEmpty(_currentOfpKey) || _localEntries.Length == 0)
                return;

            pkt = new(_localPeerId, _currentOfpKey, _localEntries, requestReply);
        }

        _net.SendAll(pkt, unreliable: false);
    }

    private void OnRemoteInventory(SceneryInventoryPacket pkt)
    {
        if (string.Equals(pkt.PeerId, _localPeerId, StringComparison.Ordinal)) return;

        bool shouldReply;
        lock (_gate)
        {
            if (!string.Equals(pkt.OfpKey, _currentOfpKey, StringComparison.Ordinal))
                return;

            _remoteInventories[pkt.PeerId] = pkt;

            // Reset acceptance if the compared scenery pair changed
            var currentKey = BuildCurrentComparisonKeyLocked();
            if (!string.Equals(_acceptedKey, currentKey, StringComparison.Ordinal))
            {
                _discrepancyAccepted = false;
                _acceptedKey = null;
            }

            shouldReply = pkt.RequestReply;
        }

        if (shouldReply)
            BroadcastLocalInventory(requestReply: false);

        PublishStatus();
    }

    private void PublishStatus()
    {
        SceneryCheckStatus status;
        lock (_gate)
        {
            if (string.IsNullOrEmpty(_currentOfpKey) || _localEntries.Length == 0 || _remoteInventories.Count == 0)
            {
                status = SceneryCheckStatus.Empty;
            }
            else
            {
                var remote = _remoteInventories.Values.First();
                var remoteByIcao = remote.Entries.ToDictionary(e => e.Icao, StringComparer.OrdinalIgnoreCase);
                var localByIcao = _localEntries.ToDictionary(e => e.Icao, StringComparer.OrdinalIgnoreCase);

                var comparisons = new List<AirportSceneryComparison>();
                foreach (var (icao, role) in _currentAirports)
                {
                    var localEntry = localByIcao.TryGetValue(icao, out var l) ? l : AirportSceneryEntry.DefaultFor(icao);
                    var remoteEntry = remoteByIcao.TryGetValue(icao, out var r) ? r : AirportSceneryEntry.DefaultFor(icao);
                    var state = CompareEntries(localEntry, remoteEntry);
                    comparisons.Add(new(icao, role, localEntry, remoteEntry, state));
                }

                // Focus mismatch gate on Departure & Arrival (Alternate is informational if present)
                var discrepancies = comparisons.Where(c => c.State != SceneryMatchState.Match).ToArray();
                var hasDiscrepancy = discrepancies.Length > 0;
                var accepted = hasDiscrepancy && _discrepancyAccepted &&
                               string.Equals(_acceptedKey, BuildCurrentComparisonKeyLocked(), StringComparison.Ordinal);
                var requiresReview = hasDiscrepancy && !accepted;

                string summary;
                string warningDetails;

                if (!hasDiscrepancy)
                {
                    summary = "Scenery: " + string.Join(", ", comparisons.Select(c => $"{c.Icao} ✓"));
                    warningDetails = string.Empty;
                }
                else
                {
                    var parts = discrepancies.Select(d =>
                        $"{d.Role} {d.Icao}: You={d.Local.DisplayName} vs Partner={d.Remote.DisplayName}");
                    warningDetails = "Scenery discrepancy — " + string.Join(" | ", parts);
                    summary = accepted
                        ? "Scenery discrepancies accepted (" + string.Join(", ", discrepancies.Select(d => d.Icao)) + ")"
                        : "Scenery mismatch detected — review below";
                }

                status = new(
                    HasComparison: true,
                    AllMatched: !hasDiscrepancy,
                    HasDiscrepancy: hasDiscrepancy,
                    DiscrepancyAccepted: accepted,
                    RequiresReview: requiresReview,
                    Summary: summary,
                    WarningDetails: warningDetails,
                    Airports: comparisons.ToArray());
            }
        }

        _status.OnNext(status);
    }

    public static SceneryMatchState CompareEntries(AirportSceneryEntry local, AirportSceneryEntry remote)
    {
        if (local.IsDefault && remote.IsDefault)
            return SceneryMatchState.Match;

        if (local.IsDefault != remote.IsDefault)
            return SceneryMatchState.AddonMismatch;

        var samePackage =
            string.Equals(local.PackageFolder, remote.PackageFolder, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(local.Title) &&
             string.Equals(local.Title, remote.Title, StringComparison.OrdinalIgnoreCase) &&
             string.Equals(local.Creator, remote.Creator, StringComparison.OrdinalIgnoreCase));

        if (!samePackage)
            return SceneryMatchState.AddonMismatch;

        if (!string.IsNullOrWhiteSpace(local.Version) &&
            !string.IsNullOrWhiteSpace(remote.Version) &&
            !string.Equals(local.Version, remote.Version, StringComparison.OrdinalIgnoreCase))
        {
            return SceneryMatchState.VersionMismatch;
        }

        return SceneryMatchState.Match;
    }

    private string BuildCurrentComparisonKeyLocked()
    {
        if (_remoteInventories.Count == 0) return _currentOfpKey;
        var remote = _remoteInventories.Values.First();
        var localPart = string.Join(";", _localEntries.Select(e => $"{e.Icao}:{e.PackageFolder}:{e.Version}"));
        var remotePart = string.Join(";", remote.Entries.Select(e => $"{e.Icao}:{e.PackageFolder}:{e.Version}"));
        return $"{_currentOfpKey}|{localPart}|{remotePart}";
    }

    internal sealed record SceneryInventoryPacket(
        string PeerId,
        string OfpKey,
        AirportSceneryEntry[] Entries,
        bool RequestReply)
    {
        public sealed class Codec : IPacketCodec<SceneryInventoryPacket>
        {
            public void Encode(SceneryInventoryPacket p, BinaryWriter bw)
            {
                bw.Write(p.PeerId);
                bw.Write(p.OfpKey);
                bw.Write(p.RequestReply);
                bw.Write(p.Entries.Length);
                foreach (var e in p.Entries)
                {
                    bw.Write(e.Icao);
                    bw.Write(e.PackageFolder);
                    bw.Write(e.Title);
                    bw.Write(e.Creator);
                    bw.Write(e.Version);
                    bw.Write(e.Source);
                }
            }

            public SceneryInventoryPacket Decode(BinaryReader br)
            {
                var peerId = br.ReadString();
                var ofpKey = br.ReadString();
                var reqReply = br.ReadBoolean();
                var count = br.ReadInt32();
                var entries = new AirportSceneryEntry[count];
                for (var i = 0; i < count; i++)
                {
                    entries[i] = new(
                        Icao: br.ReadString(),
                        PackageFolder: br.ReadString(),
                        Title: br.ReadString(),
                        Creator: br.ReadString(),
                        Version: br.ReadString(),
                        Source: br.ReadString());
                }

                return new(peerId, ofpKey, entries, reqReply);
            }
        }
    }
}
