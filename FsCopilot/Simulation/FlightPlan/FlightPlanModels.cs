namespace FsCopilot.Simulation.FlightPlan;

using Network;

public sealed record SharedFlightPlanPacket(
    string OfpId,
    string SimBriefUser,
    string Callsign,
    string OriginIcao,
    string DestinationIcao,
    string AlternateIcao,
    string AircraftIcao,
    string Route,
    int CruiseAltitudeFt,
    int CostIndex,
    int BlockFuelKg,
    int ZeroFuelWeightKg,
    int PassengerCount,
    string CoRouteName,
    string? PmdgRteContent,
    string? PmdgWxContent,
    string? MsfsPlnContent,
    string? IniA350FplContent = null)
{
    public sealed class Codec : IPacketCodec<SharedFlightPlanPacket>
    {
        public void Encode(SharedFlightPlanPacket p, BinaryWriter bw)
        {
            bw.Write(p.OfpId);
            bw.Write(p.SimBriefUser);
            bw.Write(p.Callsign);
            bw.Write(p.OriginIcao);
            bw.Write(p.DestinationIcao);
            bw.Write(p.AlternateIcao);
            bw.Write(p.AircraftIcao);
            bw.Write(p.Route);
            bw.Write(p.CruiseAltitudeFt);
            bw.Write(p.CostIndex);
            bw.Write(p.BlockFuelKg);
            bw.Write(p.ZeroFuelWeightKg);
            bw.Write(p.PassengerCount);
            bw.Write(p.CoRouteName);
            WriteNullable(bw, p.PmdgRteContent);
            WriteNullable(bw, p.PmdgWxContent);
            WriteNullable(bw, p.MsfsPlnContent);
            WriteNullable(bw, p.IniA350FplContent);
        }

        public SharedFlightPlanPacket Decode(BinaryReader br) => new(
            OfpId: br.ReadString(),
            SimBriefUser: br.ReadString(),
            Callsign: br.ReadString(),
            OriginIcao: br.ReadString(),
            DestinationIcao: br.ReadString(),
            AlternateIcao: br.ReadString(),
            AircraftIcao: br.ReadString(),
            Route: br.ReadString(),
            CruiseAltitudeFt: br.ReadInt32(),
            CostIndex: br.ReadInt32(),
            BlockFuelKg: br.ReadInt32(),
            ZeroFuelWeightKg: br.ReadInt32(),
            PassengerCount: br.ReadInt32(),
            CoRouteName: br.ReadString(),
            PmdgRteContent: ReadNullable(br),
            PmdgWxContent: ReadNullable(br),
            MsfsPlnContent: ReadNullable(br),
            IniA350FplContent: ReadNullable(br));

        private static void WriteNullable(BinaryWriter bw, string? val)
        {
            bw.Write(val is not null);
            if (val is not null) bw.Write(val);
        }

        private static string? ReadNullable(BinaryReader br) =>
            br.ReadBoolean() ? br.ReadString() : null;
    }
}

public sealed record SharedFlightPlanRequestPacket(string Requester)
{
    public sealed class Codec : IPacketCodec<SharedFlightPlanRequestPacket>
    {
        public void Encode(SharedFlightPlanRequestPacket p, BinaryWriter bw) => bw.Write(p.Requester);
        public SharedFlightPlanRequestPacket Decode(BinaryReader br) => new(br.ReadString());
    }
}

public sealed record FlightPlanDeploymentResult(
    int PmdgFoldersUpdated,
    string? SavedPlnPath,
    bool LoadedViaSimConnect,
    bool PmdgRteWritten = false,
    bool IniA350FplWritten = false);

public sealed record FlightPlanSyncStatus(
    bool HasPlan,
    bool IsFetching,
    string Summary,
    string SimBriefUser,
    string Route,
    string CoRouteName,
    bool PmdgRteSaved,
    bool MsfsPlnLoaded,
    string? Note)
{
    public static readonly FlightPlanSyncStatus Empty = new(
        false, false, string.Empty, string.Empty, string.Empty, string.Empty, false, false, null);
}
