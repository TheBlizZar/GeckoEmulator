using System.Net;
using System.Text;

namespace GeckoEmulator.P2P;

public enum GmMessageType : sbyte
{
    Hello = 0,
    Goodbye = 1,
    HostHello = 2,
    RosterElement = 3,
    RosterAck = 4,
    Join = 5,
    JoinQuery = 6,
    JoinQueryResult = 7,
    FullMesh = 8,
    JoinComplete = 9,
    Leave = 10,
    ConnectionEstablished = 11,
    ConnectionLost = 12,
    PlayerAttributeRequest = 13,
    PlayerAttributeUpdate = 14,
    HostPropertyUpdate = 15,
    StartRequest = 16,
    Stub17 = 17,
    Start = 18,
    End = 19,
    VoipChange = 20,
    VoipReceiverChange = 21,
    HostMigrationFinish = 22,
    PlaygroupChange = 23,
}

public static class GmPlayerState
{
    public const sbyte Approved = 3;
    public const sbyte Joined = 5;
    public const sbyte Active = 6;
}

public sealed record GmNetAddress(sbyte Kind, uint Ip1, ushort Port1, uint Ip2 = 0, ushort Port2 = 0)
{
    public const sbyte KindIpPair = 0;
    public const sbyte KindSingle = 2;

    public static GmNetAddress IpPair(IPEndPoint first, IPEndPoint second)
        => new(KindIpPair, ToUInt(first.Address), (ushort)first.Port, ToUInt(second.Address), (ushort)second.Port);

    public static uint ToUInt(IPAddress address)
    {
        var b = address.MapToIPv4().GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    public static string Format(uint ip, ushort port) => $"{ip >> 24}.{(ip >> 16) & 0xFF}.{(ip >> 8) & 0xFF}.{ip & 0xFF}:{port}";

    internal static GmNetAddress Read(ref GmReader r)
    {
        var kind = r.I8();
        return kind switch
        {
            KindIpPair => new GmNetAddress(kind, r.U32(), r.U16(), r.U32(), r.U16()),
            KindSingle => new GmNetAddress(kind, r.U32(), r.U16()),
            _ => throw new GmFormatException($"Type d'adresse joueur inconnu ({kind})."),
        };
    }

    internal void Write(GmWriter w)
    {
        w.I8(Kind);
        switch (Kind)
        {
            case KindIpPair: w.U32(Ip1).U16(Port1).U32(Ip2).U16(Port2); break;
            case KindSingle: w.U32(Ip1).U16(Port1); break;
            default: throw new InvalidOperationException($"Type d'adresse joueur inconnu ({Kind}).");
        }
    }

    public override string ToString() => Kind switch
    {
        KindIpPair => $"[{Format(Ip1, Port1)} / {Format(Ip2, Port2)}]",
        _ => $"[type {Kind} {Format(Ip1, Port1)}]",
    };
}

public sealed record GmPlayerRecord(
    int PlayerId,
    int ParticipantSlot,
    int ObserverSlot,
    string Name,
    long UserId,
    sbyte State,
    ulong ExtraId,
    sbyte Unknown34,
    GmNetAddress Address,
    bool Unknown3B,
    long PlaygroupId)
{
    public static GmPlayerRecord Create(int playerId, int participantSlot, string name, long userId, sbyte state, GmNetAddress address)
        => new(playerId, participantSlot, -1, name, userId, state, 0, 0, address, false, 0);

    internal static GmPlayerRecord Read(ref GmReader r)
        => new(r.I32(), r.I32(), r.I32(), r.String(), r.I64(), r.I8(), r.U64(), r.I8(), GmNetAddress.Read(ref r), r.Bool(), r.I64());

    internal void Write(GmWriter w)
    {
        w.I32(PlayerId).I32(ParticipantSlot).I32(ObserverSlot).String(Name).I64(UserId).I8(State).U64(ExtraId).I8(Unknown34);
        Address.Write(w);
        w.Bool(Unknown3B).I64(PlaygroupId);
    }

    public override string ToString()
        => $"{{PID {PlayerId}, place {ParticipantSlot}/{ObserverSlot}, \"{Name}\", uid {UserId}, état {State}, x={ExtraId}, y={Unknown34}, " +
           $"adr {Address}, z={Unknown3B}, pg={PlaygroupId}}}";
}

public readonly record struct GmSlotCapacity(ushort Capacity, bool Enabled)
{
    internal static GmSlotCapacity Read(ref GmReader r) => new(r.U16(), r.Bool());
    internal void Write(GmWriter w) => w.U16(Capacity).Bool(Enabled);
    public override string ToString() => $"{Capacity}{(Enabled ? "" : " (désactivé)")}";
}

public abstract record GmSystemMessage
{
    public const byte SystemChannel = 1;

    public const short ProtocolVersion = 20;

    public abstract GmMessageType Type { get; }

    public virtual bool VerifiedOnCapture => false;

    protected abstract void WriteFields(GmWriter w);

    public byte[] Encode()
    {
        var w = new GmWriter();
        w.U8(SystemChannel).I8((sbyte)Type);
        WriteFields(w);
        return w.ToArray();
    }

    public NetGameLinkFrame ToFrame(NglSync? sync = null) => NetGameLinkFrame.UserData(Encode(), reliable: true, sync);

    public static bool IsSystem(ReadOnlySpan<byte> nglBody) => nglBody.Length >= 2 && nglBody[0] == SystemChannel;

    public static GmSystemMessage Parse(ReadOnlySpan<byte> nglBody)
    {
        if (!IsSystem(nglBody)) throw new GmFormatException("Pas un message système GM (isSystem ≠ 1 ou corps trop court).");
        var rawType = (sbyte)(nglBody[1] - 0x80);
        var fields = nglBody[2..];
        try
        {
            var r = new GmReader(fields);
            GmSystemMessage? message = (GmMessageType)rawType switch
            {
                GmMessageType.Hello => new GmHello(r.I16(), r.String()),
                GmMessageType.Goodbye => new GmGoodbye(),
                GmMessageType.HostHello => GmHostHello.Read(ref r),
                GmMessageType.RosterElement => new GmRosterElement(GmPlayerRecord.Read(ref r)),
                GmMessageType.RosterAck => new GmRosterAck(),
                GmMessageType.Join => new GmJoin(r.I32(), GmPlayerRecord.Read(ref r)),
                GmMessageType.JoinQuery => new GmJoinQuery(r.I64()),
                GmMessageType.JoinQueryResult => new GmJoinQueryResult(r.I64(), r.U8()),
                GmMessageType.FullMesh => new GmFullMesh(r.I32()),
                GmMessageType.JoinComplete => new GmJoinComplete(r.I32(), r.Rest()),
                GmMessageType.Leave => new GmLeave(r.I32(), r.I8()),
                GmMessageType.ConnectionEstablished => new GmConnectionEstablished(r.I32()),
                GmMessageType.ConnectionLost => new GmConnectionLost(r.I32()),
                GmMessageType.PlayerAttributeRequest => new GmPlayerAttributeRequest(r.I32(), r.Blob()),
                GmMessageType.PlayerAttributeUpdate => new GmPlayerAttributeUpdate(r.I32(), r.Blob()),
                GmMessageType.HostPropertyUpdate => GmHostPropertyUpdate.Read(ref r),
                GmMessageType.StartRequest => new GmStartRequest(),
                GmMessageType.Start => new GmStart(),
                GmMessageType.End => new GmEnd(),
                GmMessageType.VoipChange => new GmVoipChange(r.I32(), r.Bool()),
                GmMessageType.VoipReceiverChange => GmVoipReceiverChange.Read(ref r),
                GmMessageType.HostMigrationFinish => new GmHostMigrationFinish(),
                GmMessageType.PlaygroupChange => new GmPlaygroupChange(r.I32(), r.I64(), r.Bool()),
                _ => null,
            };
            if (message is null) return new GmUnknownMessage(rawType, fields.ToArray(), "type sans décodeur typé");
            r.ExpectEnd($"message GM {(GmMessageType)rawType}");
            return message;
        }
        catch (GmFormatException e)
        {
            return new GmUnknownMessage(rawType, fields.ToArray(), e.Message);
        }
    }

    internal static string Hex(byte[] data, int max = 48)
        => data.Length <= max ? Convert.ToHexString(data).ToLowerInvariant() : Convert.ToHexString(data, 0, max).ToLowerInvariant() + $"…({data.Length}o)";
}

public sealed record GmHello(short Version, string Ticket) : GmSystemMessage
{
    public GmHello(string ticket) : this(ProtocolVersion, ticket) { }
    public override GmMessageType Type => GmMessageType.Hello;
    public override bool VerifiedOnCapture => true;
    protected override void WriteFields(GmWriter w) => w.I16(Version).String(Ticket);
}

public sealed record GmGoodbye : GmSystemMessage
{
    public override GmMessageType Type => GmMessageType.Goodbye;
    public override bool VerifiedOnCapture => true;
    protected override void WriteFields(GmWriter w) { }
}

public sealed record GmHostHello(
    short Version,
    string GameName,
    short Unused,
    sbyte MeshMode,
    sbyte Unknown220,
    sbyte UnknownA8,
    ushort UnknownAC,
    bool FlagB8,
    bool Ranked,
    bool InProgress,
    bool FlagB2,
    sbyte UnknownB4,
    bool FlagB9,
    GmSlotCapacity Participants,
    GmSlotCapacity Observers,
    ulong Reserved,
    ushort PlayerCount,
    GmPlayerRecord? HostPlayer) : GmSystemMessage
{
    public override GmMessageType Type => GmMessageType.HostHello;
    public override bool VerifiedOnCapture => true;

    public static GmHostHello ForRebroadcaster(string gameName, ushort maxPlayers, ushort rosterCount, sbyte meshMode = 2)
        => new(ProtocolVersion, gameName, 0, meshMode, 0, 1, 0, false, false, false, false, 0, false,
            new GmSlotCapacity(maxPlayers, true), new GmSlotCapacity(0, false), 0, rosterCount, null);

    internal static GmHostHello Read(ref GmReader r)
    {
        var version = r.I16();
        var name = r.String();
        var unused = r.I16();
        var mesh = r.I8();
        var u220 = r.I8();
        var a8 = r.I8();
        var ac = r.U16();
        var b8 = r.Bool();
        var ranked = r.Bool();
        var inProgress = r.Bool();
        var b2 = r.Bool();
        var b4 = r.I8();
        var b9 = r.Bool();
        var participants = GmSlotCapacity.Read(ref r);
        var observers = GmSlotCapacity.Read(ref r);
        var reserved = r.U64();
        var count = r.U16();
        var host = r.Bool() ? GmPlayerRecord.Read(ref r) : null;
        return new GmHostHello(version, name, unused, mesh, u220, a8, ac, b8, ranked, inProgress, b2, b4, b9,
            participants, observers, reserved, count, host);
    }

    protected override void WriteFields(GmWriter w)
    {
        w.I16(Version).String(GameName).I16(Unused).I8(MeshMode).I8(Unknown220).I8(UnknownA8).U16(UnknownAC)
            .Bool(FlagB8).Bool(Ranked).Bool(InProgress).Bool(FlagB2).I8(UnknownB4).Bool(FlagB9);
        Participants.Write(w);
        Observers.Write(w);
        w.U64(Reserved).U16(PlayerCount).Bool(HostPlayer is not null);
        HostPlayer?.Write(w);
    }
}

public sealed record GmRosterElement(GmPlayerRecord Player) : GmSystemMessage
{
    public override GmMessageType Type => GmMessageType.RosterElement;
    public override bool VerifiedOnCapture => true;
    protected override void WriteFields(GmWriter w) => Player.Write(w);
}

public sealed record GmRosterAck : GmSystemMessage
{
    public override GmMessageType Type => GmMessageType.RosterAck;
    public override bool VerifiedOnCapture => true;
    protected override void WriteFields(GmWriter w) { }
}

public sealed record GmJoin(int PlayerId, GmPlayerRecord Player) : GmSystemMessage
{
    public override GmMessageType Type => GmMessageType.Join;
    public override bool VerifiedOnCapture => true;
    protected override void WriteFields(GmWriter w) { w.I32(PlayerId); Player.Write(w); }
}

public sealed record GmJoinQuery(long UserId) : GmSystemMessage
{
    public override GmMessageType Type => GmMessageType.JoinQuery;
    protected override void WriteFields(GmWriter w) => w.I64(UserId);
}

public sealed record GmJoinQueryResult(long UserId, byte Result) : GmSystemMessage
{
    public override GmMessageType Type => GmMessageType.JoinQueryResult;
    protected override void WriteFields(GmWriter w) => w.I64(UserId).U8(Result);
}

public sealed record GmFullMesh(int PlayerId) : GmSystemMessage
{
    public override GmMessageType Type => GmMessageType.FullMesh;
    public override bool VerifiedOnCapture => true;
    protected override void WriteFields(GmWriter w) => w.I32(PlayerId);
}

public sealed record GmJoinComplete(int PlayerId, byte[] Extra) : GmSystemMessage
{
    public GmJoinComplete(int playerId) : this(playerId, []) { }
    public override GmMessageType Type => GmMessageType.JoinComplete;
    public override bool VerifiedOnCapture => true;
    protected override void WriteFields(GmWriter w) => w.I32(PlayerId).Bytes(Extra);
    public override string ToString() => $"GmJoinComplete {{ PlayerId = {PlayerId}, Extra = {Hex(Extra)} }}";
}

public sealed record GmLeave(int PlayerId, sbyte Reason) : GmSystemMessage
{
    public override GmMessageType Type => GmMessageType.Leave;
    protected override void WriteFields(GmWriter w) => w.I32(PlayerId).I8(Reason);
}

public sealed record GmConnectionEstablished(int PlayerId) : GmSystemMessage
{
    public override GmMessageType Type => GmMessageType.ConnectionEstablished;
    protected override void WriteFields(GmWriter w) => w.I32(PlayerId);
}

public sealed record GmConnectionLost(int PlayerId) : GmSystemMessage
{
    public override GmMessageType Type => GmMessageType.ConnectionLost;
    protected override void WriteFields(GmWriter w) => w.I32(PlayerId);
}

public sealed record GmPlayerAttributeRequest(int PlayerId, byte[] Data) : GmSystemMessage
{
    public override GmMessageType Type => GmMessageType.PlayerAttributeRequest;
    protected override void WriteFields(GmWriter w) => w.I32(PlayerId).Blob(Data);
    public override string ToString() => $"GmPlayerAttributeRequest {{ PlayerId = {PlayerId}, Data = \"{Encoding.Latin1.GetString(Data)}\" }}";
}

public sealed record GmPlayerAttributeUpdate(int PlayerId, byte[] Data) : GmSystemMessage
{
    public override GmMessageType Type => GmMessageType.PlayerAttributeUpdate;
    protected override void WriteFields(GmWriter w) => w.I32(PlayerId).Blob(Data);
    public override string ToString() => $"GmPlayerAttributeUpdate {{ PlayerId = {PlayerId}, Data = \"{Encoding.Latin1.GetString(Data)}\" }}";
}

public sealed record GmHostPropertyUpdate(
    bool Ranked,
    bool InProgress,
    bool FlagB2,
    sbyte UnknownB4,
    sbyte UnknownA8,
    ushort UnknownAC,
    GmSlotCapacity Participants,
    GmSlotCapacity Observers,
    string GameName) : GmSystemMessage
{
    public override GmMessageType Type => GmMessageType.HostPropertyUpdate;

    internal static GmHostPropertyUpdate Read(ref GmReader r)
        => new(r.Bool(), r.Bool(), r.Bool(), r.I8(), r.I8(), r.U16(), GmSlotCapacity.Read(ref r), GmSlotCapacity.Read(ref r), r.String());

    protected override void WriteFields(GmWriter w)
    {
        w.Bool(Ranked).Bool(InProgress).Bool(FlagB2).I8(UnknownB4).I8(UnknownA8).U16(UnknownAC);
        Participants.Write(w);
        Observers.Write(w);
        w.String(GameName);
    }
}

public sealed record GmStartRequest : GmSystemMessage
{
    public override GmMessageType Type => GmMessageType.StartRequest;
    protected override void WriteFields(GmWriter w) { }
}

public sealed record GmStart : GmSystemMessage
{
    public override GmMessageType Type => GmMessageType.Start;
    protected override void WriteFields(GmWriter w) { }
}

public sealed record GmEnd : GmSystemMessage
{
    public override GmMessageType Type => GmMessageType.End;
    protected override void WriteFields(GmWriter w) { }
}

public sealed record GmVoipChange(int PlayerId, bool Enabled) : GmSystemMessage
{
    public override GmMessageType Type => GmMessageType.VoipChange;
    protected override void WriteFields(GmWriter w) => w.I32(PlayerId).Bool(Enabled);
}

public sealed record GmVoipReceiverChange(int[] Enabled, int[] Disabled) : GmSystemMessage
{
    public override GmMessageType Type => GmMessageType.VoipReceiverChange;

    internal static GmVoipReceiverChange Read(ref GmReader r)
    {
        var enabled = new int[r.U8()];
        for (var i = 0; i < enabled.Length; i++) enabled[i] = r.I32();
        var disabled = new int[r.U8()];
        for (var i = 0; i < disabled.Length; i++) disabled[i] = r.I32();
        return new GmVoipReceiverChange(enabled, disabled);
    }

    protected override void WriteFields(GmWriter w)
    {
        w.U8(checked((byte)Enabled.Length));
        foreach (var pid in Enabled) w.I32(pid);
        w.U8(checked((byte)Disabled.Length));
        foreach (var pid in Disabled) w.I32(pid);
    }

    public override string ToString() => $"GmVoipReceiverChange {{ Enabled = [{string.Join(",", Enabled)}], Disabled = [{string.Join(",", Disabled)}] }}";
}

public sealed record GmHostMigrationFinish : GmSystemMessage
{
    public override GmMessageType Type => GmMessageType.HostMigrationFinish;
    protected override void WriteFields(GmWriter w) { }
}

public sealed record GmPlaygroupChange(int PlayerId, long PlaygroupId, bool Flag) : GmSystemMessage
{
    public override GmMessageType Type => GmMessageType.PlaygroupChange;
    protected override void WriteFields(GmWriter w) => w.I32(PlayerId).I64(PlaygroupId).Bool(Flag);
}

public sealed record GmUnknownMessage(sbyte RawType, byte[] Fields, string? Error = null) : GmSystemMessage
{
    public override GmMessageType Type => (GmMessageType)RawType;
    protected override void WriteFields(GmWriter w) => w.Bytes(Fields);
    public override string ToString() => $"GmUnknownMessage {{ Type = {RawType}, Fields = {Hex(Fields)}{(Error is null ? "" : $", Error = {Error}")} }}";
}
