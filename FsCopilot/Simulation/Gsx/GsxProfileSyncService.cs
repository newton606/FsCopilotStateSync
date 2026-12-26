namespace FsCopilot.Simulation.Gsx;

using System.Security.Cryptography;
using FlightPlan;
using Network;

public sealed record GsxAirportProfileFile(string Icao, string FileName, long SizeBytes, string Sha256, bool IsPythonScript);

public sealed record GsxProfileSyncStatus(
    bool HasComparison,
    bool AllMatched,
    bool RequiresReview,
    bool CanSyncFromHost,
    bool Accepted,
    bool IsSyncing,
    string Summary,
    string WarningDetails)
{
    public static readonly GsxProfileSyncStatus Empty = new(
        false, true, false, false, false, false, string.Empty, string.Empty);
}

/// <summary>
/// Scans %APPDATA%\virtuali\GSX\MSFS for departure &amp; arrival GSX airport profiles (.ini / .py),
/// compares SHA-256 hashes between Host and Slave, and supports one-click safe Host -&gt; Slave
/// synchronization of .ini airport profiles (with automatic non-destructive backup of any local
/// conflicting .ini files; companion .py scripts are reported rather than auto-executed).
/// </summary>
public sealed class GsxProfileSyncService : IDisposable
{
    private const int ChunkBytes = 16 * 1024;
    private const int MaxIniFileBytes = 2 * 1024 * 1024;

    private readonly INetwork _net;
    private readonly MasterSwitch _masterSwitch;
    private readonly FlightPlanSyncService _flightPlanSync;
    private readonly string _profileDir;
    private readonly string _localPeerId;
    private readonly CompositeDisposable _d = new();
    private readonly BehaviorSubject<GsxProfileSyncStatus> _status = new(GsxProfileSyncStatus.Empty);
    private readonly Lock _gate = new();

    private readonly Dictionary<string, GsxProfileInventoryPacket> _remoteInventories = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IncomingFileTransfer> _incomingTransfers = new(StringComparer.OrdinalIgnoreCase);

    private string _activePlanKey = string.Empty;
    private string[] _activeIcaos = [];
    private GsxAirportProfileFile[] _localFiles = [];
    private bool _hasConnectedPeers;
    private bool _accepted;
    private string? _acceptedPlanKey;
    private bool _isSyncing;
    private string? _lastSyncNote;

    public IObservable<GsxProfileSyncStatus> Status => _status.AsObservable();
    public GsxProfileSyncStatus CurrentStatus => _status.Value;

    public GsxProfileSyncService(
        INetwork net,
        MasterSwitch masterSwitch,
        FlightPlanSyncService flightPlanSync,
        string localPeerId,
        string? gsxMsfsProfileDir = null)
    {
        _net = net;
        _masterSwitch = masterSwitch;
        _flightPlanSync = flightPlanSync;
        _localPeerId = localPeerId;
        _profileDir = gsxMsfsProfileDir ?? GetDefaultGsxProfileDirectory();

        _net.RegisterPacket<GsxProfileInventoryPacket, GsxProfileInventoryPacket.Codec>();
        _net.RegisterPacket<GsxProfileSyncRequestPacket, GsxProfileSyncRequestPacket.Codec>();
        _net.RegisterPacket<GsxProfileChunkPacket, GsxProfileChunkPacket.Codec>();

        _d.Add(_flightPlanSync.Status.Subscribe(_ => OnFlightPlanChanged()));
        _d.Add(_net.Peers.Subscribe(OnPeersChanged));
        _d.Add(_masterSwitch.Master.DistinctUntilChanged().Subscribe(_ => PublishStatus()));
        _d.Add(_net.Stream<GsxProfileInventoryPacket>().Subscribe(OnRemoteInventory));
        _d.Add(_net.Stream<GsxProfileSyncRequestPacket>().Subscribe(OnSyncRequest));
        _d.Add(_net.Stream<GsxProfileChunkPacket>().Subscribe(OnProfileChunk));
    }

    public static string GetDefaultGsxProfileDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "virtuali", "GSX", "MSFS");

    public void Dispose()
    {
        _d.Dispose();
        _status.OnCompleted();
        _status.Dispose();
    }

    public void RecheckProfiles()
    {
        ScanLocalAndBroadcast(requestReply: true);
        PublishStatus();
    }

    public void AcceptDifferences()
    {
        lock (_gate)
        {
            if (string.IsNullOrEmpty(_activePlanKey)) return;
            _accepted = true;
            _acceptedPlanKey = _activePlanKey;
        }

        Log.Information("[GSX] User accepted GSX profile discrepancies for {PlanKey}", _activePlanKey);
        PublishStatus();
    }

    /// <summary>
    /// Slave requests missing or differing .ini airport profiles from Host for the active OFP airports.
    /// </summary>
    public void SyncProfilesFromHost()
    {
        string[] icaos;
        string planKey;
        lock (_gate)
        {
            if (_masterSwitch.IsMaster || !_hasConnectedPeers || _activeIcaos.Length == 0)
                return;
            icaos = _activeIcaos.ToArray();
            planKey = _activePlanKey;
            _isSyncing = true;
            _lastSyncNote = null;
        }

        Log.Information("[GSX] Requesting airport .ini profiles from Host for {Icaos}", string.Join(", ", icaos));
        _net.SendAll(new GsxProfileSyncRequestPacket(planKey, icaos), unreliable: false);
        PublishStatus();
    }

    public GsxAirportProfileFile[] ScanLocalProfiles(IEnumerable<string> icaos)
    {
        var normalized = icaos
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim().ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();

        if (normalized.Length == 0 || !Directory.Exists(_profileDir))
            return [];

        var results = new List<GsxAirportProfileFile>();
        try
        {
            foreach (var filePath in Directory.EnumerateFiles(_profileDir, "*", SearchOption.TopDirectoryOnly))
            {
                var fileName = Path.GetFileName(filePath);
                var ext = Path.GetExtension(fileName);
                var isIni = ext.Equals(".ini", StringComparison.OrdinalIgnoreCase);
                var isPy = ext.Equals(".py", StringComparison.OrdinalIgnoreCase);
                if (!isIni && !isPy) continue;

                var matchedIcao = normalized.FirstOrDefault(icao => MatchesIcaoFileName(fileName, icao));
                if (matchedIcao is null) continue;

                var fi = new FileInfo(filePath);
                if (!fi.Exists || fi.Length > MaxIniFileBytes) continue;

                var hash = ComputeSha256Hex(filePath);
                results.Add(new(matchedIcao, fileName, fi.Length, hash, isPy));
            }
        }
        catch (Exception e)
        {
            Log.Warning(e, "[GSX] Error scanning GSX profiles in {Dir}", _profileDir);
        }

        return results
            .OrderBy(f => f.Icao, StringComparer.Ordinal)
            .ThenBy(f => f.FileName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool MatchesIcaoFileName(string fileName, string icao)
    {
        if (!fileName.StartsWith(icao, StringComparison.OrdinalIgnoreCase)) return false;
        if (fileName.Length == icao.Length) return false;
        var sep = fileName[icao.Length];
        return sep is '-' or '_' or '.' or ' ';
    }

    private static string ComputeSha256Hex(string filePath)
    {
        var bytes = File.ReadAllBytes(filePath);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private void OnFlightPlanChanged()
    {
        var plan = _flightPlanSync.ActivePlan;
        if (plan is null) return;

        var icaos = new[] { plan.OriginIcao, plan.DestinationIcao }
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim().ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (icaos.Length == 0) return;

        var planKey = $"{plan.OfpId}|{string.Join("|", icaos)}";
        bool changed;
        lock (_gate)
        {
            changed = !string.Equals(_activePlanKey, planKey, StringComparison.Ordinal);
            _activePlanKey = planKey;
            _activeIcaos = icaos;
            if (changed)
            {
                _remoteInventories.Clear();
                _incomingTransfers.Clear();
                _accepted = false;
                _acceptedPlanKey = null;
                _isSyncing = false;
                _lastSyncNote = null;
            }
        }

        if (changed)
            ScanLocalAndBroadcast(requestReply: true);

        PublishStatus();
    }

    private void OnPeersChanged(ICollection<Peer> peers)
    {
        var ids = peers.Select(p => p.PeerId).ToHashSet(StringComparer.Ordinal);
        bool shouldBroadcast;
        lock (_gate)
        {
            var wasConnected = _hasConnectedPeers;
            _hasConnectedPeers = ids.Count > 0;
            foreach (var stale in _remoteInventories.Keys.Where(k => !ids.Contains(k)).ToArray())
                _remoteInventories.Remove(stale);

            shouldBroadcast = !wasConnected && _hasConnectedPeers && _activeIcaos.Length > 0;
        }

        if (shouldBroadcast)
            ScanLocalAndBroadcast(requestReply: true);

        PublishStatus();
    }

    private void ScanLocalAndBroadcast(bool requestReply)
    {
        string[] icaos;
        string planKey;
        bool hasPeers;
        lock (_gate)
        {
            icaos = _activeIcaos;
            planKey = _activePlanKey;
            hasPeers = _hasConnectedPeers;
        }

        if (icaos.Length == 0) return;

        var files = ScanLocalProfiles(icaos);
        lock (_gate) _localFiles = files;

        if (!hasPeers) return;
        _net.SendAll(new GsxProfileInventoryPacket(_localPeerId, planKey, _masterSwitch.IsMaster, files, requestReply), unreliable: false);
    }

    private void OnRemoteInventory(GsxProfileInventoryPacket pkt)
    {
        if (string.Equals(pkt.PeerId, _localPeerId, StringComparison.Ordinal)) return;

        bool shouldReply;
        lock (_gate)
        {
            _remoteInventories[pkt.PeerId] = pkt;
            shouldReply = pkt.RequestReply && string.Equals(pkt.PlanKey, _activePlanKey, StringComparison.Ordinal);
        }

        if (shouldReply)
            ScanLocalAndBroadcast(requestReply: false);

        PublishStatus();
    }

    private void OnSyncRequest(GsxProfileSyncRequestPacket req)
    {
        if (!_masterSwitch.IsMaster) return;

        var files = ScanLocalProfiles(req.Icaos)
            .Where(f => !f.IsPythonScript) // Only transmit safe declarative .ini profiles
            .ToArray();

        if (files.Length == 0)
        {
            Log.Information("[GSX] Host has no custom .ini airport profiles to send for {Icaos}", string.Join(", ", req.Icaos));
            return;
        }

        foreach (var file in files)
        {
            var fullPath = Path.Combine(_profileDir, file.FileName);
            if (!File.Exists(fullPath)) continue;

            var bytes = File.ReadAllBytes(fullPath);
            if (bytes.Length == 0 || bytes.Length > MaxIniFileBytes) continue;

            var totalChunks = (bytes.Length + ChunkBytes - 1) / ChunkBytes;
            for (var i = 0; i < totalChunks; i++)
            {
                var offset = i * ChunkBytes;
                var count = Math.Min(ChunkBytes, bytes.Length - offset);
                var slice = new byte[count];
                Buffer.BlockCopy(bytes, offset, slice, 0, count);

                _net.SendAll(new GsxProfileChunkPacket(
                    req.PlanKey,
                    file.Icao,
                    file.FileName,
                    file.Sha256,
                    i,
                    totalChunks,
                    slice), unreliable: false);
            }

            Log.Information("[GSX] Sent airport profile {FileName} ({Bytes} B in {Chunks} chunk(s)) to Slave",
                file.FileName, bytes.Length, totalChunks);
        }
    }

    private void OnProfileChunk(GsxProfileChunkPacket chunk)
    {
        if (_masterSwitch.IsMaster) return;

        // Strict filename & extension safety validation (no path traversal, .ini only)
        var safeName = Path.GetFileName(chunk.FileName);
        if (string.IsNullOrWhiteSpace(safeName) ||
            !safeName.EndsWith(".ini", StringComparison.OrdinalIgnoreCase) ||
            !MatchesIcaoFileName(safeName, chunk.Icao))
        {
            Log.Warning("[GSX] Rejected unsafe GSX profile filename: {FileName}", chunk.FileName);
            return;
        }

        if (chunk.TotalChunks <= 0 || chunk.ChunkIndex < 0 || chunk.ChunkIndex >= chunk.TotalChunks)
            return;

        byte[]? completedBytes = null;
        lock (_gate)
        {
            if (!_incomingTransfers.TryGetValue(safeName, out var xfer) || xfer.TotalChunks != chunk.TotalChunks)
            {
                xfer = new IncomingFileTransfer(chunk.Icao, safeName, chunk.ExpectedSha256, chunk.TotalChunks);
                _incomingTransfers[safeName] = xfer;
            }

            xfer.Chunks[chunk.ChunkIndex] = chunk.Data;
            if (xfer.IsComplete)
            {
                completedBytes = xfer.Combine();
                _incomingTransfers.Remove(safeName);
            }
        }

        if (completedBytes is null) return;

        if (completedBytes.Length > MaxIniFileBytes)
        {
            Log.Warning("[GSX] Rejected oversized GSX profile {FileName} ({Bytes} B)", safeName, completedBytes.Length);
            return;
        }

        var actualHash = Convert.ToHexString(SHA256.HashData(completedBytes));
        if (!string.Equals(actualHash, chunk.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            Log.Warning("[GSX] SHA-256 mismatch for received GSX profile {FileName}; discarding", safeName);
            return;
        }

        try
        {
            Directory.CreateDirectory(_profileDir);
            BackupConflictingIniProfiles(chunk.Icao, safeName);

            var destPath = Path.Combine(_profileDir, safeName);
            File.WriteAllBytes(destPath, completedBytes);

            Log.Information("[GSX] Installed synced GSX profile {FileName} ({Bytes} B); reload GSX/Couatl to apply",
                safeName, completedBytes.Length);

            lock (_gate)
            {
                _isSyncing = false;
                _lastSyncNote = $"Synced {safeName} — restart Couatl / reload GSX";
            }

            ScanLocalAndBroadcast(requestReply: false);
            PublishStatus();
        }
        catch (Exception e)
        {
            Log.Error(e, "[GSX] Failed to save synced GSX profile {FileName}", safeName);
            lock (_gate) _isSyncing = false;
            PublishStatus();
        }
    }

    private void BackupConflictingIniProfiles(string icao, string keepFileName)
    {
        if (!Directory.Exists(_profileDir)) return;

        var existing = Directory.EnumerateFiles(_profileDir, "*.ini", SearchOption.TopDirectoryOnly)
            .Where(p =>
            {
                var name = Path.GetFileName(p);
                return MatchesIcaoFileName(name, icao) &&
                       !name.Equals(keepFileName, StringComparison.OrdinalIgnoreCase);
            })
            .ToArray();

        if (existing.Length == 0) return;

        var backupDir = Path.Combine(_profileDir, "_FsCopilot_Backup");
        Directory.CreateDirectory(backupDir);

        foreach (var oldPath in existing)
        {
            var dest = Path.Combine(backupDir, Path.GetFileName(oldPath));
            File.Copy(oldPath, dest, overwrite: true);
            File.Delete(oldPath);
            Log.Information("[GSX] Backed up conflicting local GSX profile {File} -> {Backup}",
                Path.GetFileName(oldPath), backupDir);
        }
    }

    private void PublishStatus()
    {
        GsxProfileSyncStatus status;
        lock (_gate)
        {
            if (!_hasConnectedPeers || _activeIcaos.Length == 0)
            {
                status = GsxProfileSyncStatus.Empty;
            }
            else
            {
                var remote = _remoteInventories.Values.FirstOrDefault(r =>
                    string.Equals(r.PlanKey, _activePlanKey, StringComparison.Ordinal));
                if (remote is null)
                {
                    status = GsxProfileSyncStatus.Empty;
                }
                else
                {
                var mismatches = new List<string>();
                var hostHasSyncableIni = false;
                var pyNotes = new List<string>();

                foreach (var icao in _activeIcaos)
                {
                    var localInis = _localFiles.Where(f => f.Icao == icao && !f.IsPythonScript).ToArray();
                    var remoteInis = remote.Files.Where(f => f.Icao == icao && !f.IsPythonScript).ToArray();

                    var localSet = localInis.Select(f => f.Sha256).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var remoteSet = remoteInis.Select(f => f.Sha256).ToHashSet(StringComparer.OrdinalIgnoreCase);

                    if (!localSet.SetEquals(remoteSet))
                    {
                        var localLabel = localInis.Length > 0 ? string.Join("+", localInis.Select(f => f.FileName)) : "none";
                        var remoteLabel = remoteInis.Length > 0 ? string.Join("+", remoteInis.Select(f => f.FileName)) : "none";
                        mismatches.Add($"{icao} (You: {localLabel}, Partner: {remoteLabel})");
                        if (!_masterSwitch.IsMaster && remoteInis.Length > 0)
                            hostHasSyncableIni = true;
                    }

                    // Report companion .py differences informatively (never auto-executed)
                    var localPy = _localFiles.Where(f => f.Icao == icao && f.IsPythonScript).Select(f => f.Sha256).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var remotePy = remote.Files.Where(f => f.Icao == icao && f.IsPythonScript).ToArray();
                    if (!localPy.SetEquals(remotePy.Select(f => f.Sha256)))
                    {
                        var remotePyLabel = remotePy.Length > 0 ? string.Join("+", remotePy.Select(f => f.FileName)) : "none";
                        pyNotes.Add($"{icao} .py differs (Partner: {remotePyLabel})");
                    }
                }

                var allMatched = mismatches.Count == 0 && pyNotes.Count == 0;
                var accepted = !allMatched && _accepted && string.Equals(_acceptedPlanKey, _activePlanKey, StringComparison.Ordinal);
                var requiresReview = !allMatched && !accepted;

                var detailsParts = new List<string>();
                if (mismatches.Count > 0)
                    detailsParts.Add($"GSX airport profile mismatch: {string.Join("; ", mismatches)}");
                if (pyNotes.Count > 0)
                    detailsParts.Add($"Python helper scripts (.py not auto-copied): {string.Join("; ", pyNotes)}");

                var summary = _isSyncing
                    ? "GSX profiles: Syncing .ini from Host..."
                    : allMatched
                        ? _lastSyncNote ?? $"GSX profiles match ({string.Join(", ", _activeIcaos)})"
                        : accepted
                            ? $"GSX profile differences accepted ({string.Join(", ", _activeIcaos)})"
                            : $"GSX profile mismatch ({string.Join(", ", _activeIcaos)})";

                status = new(
                    HasComparison: true,
                    AllMatched: allMatched,
                    RequiresReview: requiresReview,
                    CanSyncFromHost: hostHasSyncableIni && !_masterSwitch.IsMaster,
                    Accepted: accepted,
                    IsSyncing: _isSyncing,
                    Summary: summary,
                    WarningDetails: string.Join(" • ", detailsParts));
                }
            }
        }

        _status.OnNext(status);
    }

    private sealed class IncomingFileTransfer(string icao, string fileName, string expectedSha256, int totalChunks)
    {
        public string Icao { get; } = icao;
        public string FileName { get; } = fileName;
        public string ExpectedSha256 { get; } = expectedSha256;
        public int TotalChunks { get; } = totalChunks;
        public byte[]?[] Chunks { get; } = new byte[totalChunks][];
        public bool IsComplete => Chunks.All(c => c is not null);

        public byte[] Combine()
        {
            var totalLen = Chunks.Sum(c => c!.Length);
            var buf = new byte[totalLen];
            var pos = 0;
            foreach (var c in Chunks)
            {
                Buffer.BlockCopy(c!, 0, buf, pos, c!.Length);
                pos += c.Length;
            }
            return buf;
        }
    }

    internal sealed record GsxProfileInventoryPacket(
        string PeerId,
        string PlanKey,
        bool IsMaster,
        GsxAirportProfileFile[] Files,
        bool RequestReply)
    {
        public sealed class Codec : IPacketCodec<GsxProfileInventoryPacket>
        {
            public void Encode(GsxProfileInventoryPacket p, BinaryWriter bw)
            {
                bw.Write(p.PeerId);
                bw.Write(p.PlanKey);
                bw.Write(p.IsMaster);
                bw.Write(p.RequestReply);
                bw.Write(p.Files.Length);
                foreach (var f in p.Files)
                {
                    bw.Write(f.Icao);
                    bw.Write(f.FileName);
                    bw.Write(f.SizeBytes);
                    bw.Write(f.Sha256);
                    bw.Write(f.IsPythonScript);
                }
            }

            public GsxProfileInventoryPacket Decode(BinaryReader br)
            {
                var peerId = br.ReadString();
                var planKey = br.ReadString();
                var isMaster = br.ReadBoolean();
                var reqReply = br.ReadBoolean();
                var count = br.ReadInt32();
                var files = new GsxAirportProfileFile[count];
                for (var i = 0; i < count; i++)
                    files[i] = new(br.ReadString(), br.ReadString(), br.ReadInt64(), br.ReadString(), br.ReadBoolean());
                return new(peerId, planKey, isMaster, files, reqReply);
            }
        }
    }

    internal sealed record GsxProfileSyncRequestPacket(string PlanKey, string[] Icaos)
    {
        public sealed class Codec : IPacketCodec<GsxProfileSyncRequestPacket>
        {
            public void Encode(GsxProfileSyncRequestPacket p, BinaryWriter bw)
            {
                bw.Write(p.PlanKey);
                bw.Write(p.Icaos.Length);
                foreach (var icao in p.Icaos) bw.Write(icao);
            }

            public GsxProfileSyncRequestPacket Decode(BinaryReader br)
            {
                var key = br.ReadString();
                var count = br.ReadInt32();
                var arr = new string[count];
                for (var i = 0; i < count; i++) arr[i] = br.ReadString();
                return new(key, arr);
            }
        }
    }

    internal sealed record GsxProfileChunkPacket(
        string PlanKey,
        string Icao,
        string FileName,
        string ExpectedSha256,
        int ChunkIndex,
        int TotalChunks,
        byte[] Data)
    {
        public sealed class Codec : IPacketCodec<GsxProfileChunkPacket>
        {
            public void Encode(GsxProfileChunkPacket p, BinaryWriter bw)
            {
                bw.Write(p.PlanKey);
                bw.Write(p.Icao);
                bw.Write(p.FileName);
                bw.Write(p.ExpectedSha256);
                bw.Write(p.ChunkIndex);
                bw.Write(p.TotalChunks);
                bw.Write(p.Data.Length);
                bw.Write(p.Data);
            }

            public GsxProfileChunkPacket Decode(BinaryReader br)
            {
                var key = br.ReadString();
                var icao = br.ReadString();
                var fileName = br.ReadString();
                var sha = br.ReadString();
                var idx = br.ReadInt32();
                var total = br.ReadInt32();
                var len = br.ReadInt32();
                var data = br.ReadBytes(len);
                return new(key, icao, fileName, sha, idx, total, data);
            }
        }
    }
}
