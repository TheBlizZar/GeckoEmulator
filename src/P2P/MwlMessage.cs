using System.Buffers.Binary;

namespace GeckoEmulator.P2P;

public sealed record MwlMessage(bool Reliable, int FromPid, int ToPid, byte[] Payload)
{
    public const byte GameChannel = 0;
    public const int AllPlayers = -1;
    public const int Rebroadcaster = -2;

    public const int RoutingHeaderSize = 9;

    public bool IsToRebroadcaster => ToPid == Rebroadcaster;
    public bool IsFromRebroadcaster => FromPid == Rebroadcaster;
    public bool IsBroadcast => ToPid == AllPlayers;

    public ushort? EventId => Payload.Length >= 2 ? BinaryPrimitives.ReadUInt16BigEndian(Payload) : null;

    public static MwlMessage ToRb(int fromPid, RbMessage message, bool reliable)
        => new(reliable, fromPid, Rebroadcaster, message.Encode());

    public static MwlMessage FromRb(int toPid, RbMessage message, bool reliable = false)
        => new(reliable, Rebroadcaster, toPid, message.Encode());

    public static bool IsGame(ReadOnlySpan<byte> nglBody) => nglBody.Length >= 1 + RoutingHeaderSize && nglBody[0] == GameChannel;

    public static bool TryParse(ReadOnlySpan<byte> nglBody, out MwlMessage message)
    {
        message = null!;
        if (!IsGame(nglBody)) return false;
        var r = new GmReader(nglBody[1..]);
        var reliable = r.U8();
        if (reliable > 1) return false;
        message = new MwlMessage(reliable == 1, r.I32(), r.I32(), r.Rest());
        return true;
    }

    public static MwlMessage Parse(ReadOnlySpan<byte> nglBody)
        => TryParse(nglBody, out var message) ? message : throw new GmFormatException("Pas un message MWL routé.");

    public byte[] Encode()
        => new GmWriter(1 + RoutingHeaderSize + Payload.Length).U8(GameChannel).Bool(Reliable).I32(FromPid).I32(ToPid).Bytes(Payload).ToArray();

    public NetGameLinkFrame ToFrame(NglSync? sync = null) => NetGameLinkFrame.UserData(Encode(), Reliable, sync);

    public RbMessage? TryGetRbMessage() => IsToRebroadcaster || IsFromRebroadcaster ? RbMessage.Parse(Payload) : null;

    public override string ToString()
    {
        static string Pid(int pid) => pid switch { AllPlayers => "tous", Rebroadcaster => "RB", _ => $"PID{pid}" };
        return $"MWL {(Reliable ? "fiable" : "rapide")} {Pid(FromPid)}->{Pid(ToPid)} {Payload.Length}o" +
               (EventId is { } ev ? $" ev={ev:x4}" : "");
    }
}

public enum RbMessageType : sbyte
{
    SetJoinMode = 0,
    TimeRequest = 2,
    TimeResponse = 3,
    SetRbAttributes = 4,
}

public abstract record RbMessage
{
    public abstract RbMessageType Type { get; }

    protected abstract void WriteFields(GmWriter w);

    public byte[] Encode()
    {
        var w = new GmWriter(32);
        w.I8((sbyte)Type);
        WriteFields(w);
        return w.ToArray();
    }

    public static RbMessage Parse(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 1) return new RbUnknownMessage(0, [], "charge RB vide");
        var rawType = (sbyte)(payload[0] - 0x80);
        var fields = payload[1..];
        try
        {
            var r = new GmReader(fields);
            RbMessage? message = (RbMessageType)rawType switch
            {
                RbMessageType.SetJoinMode => new RbSetJoinMode(r.Bool()),
                RbMessageType.TimeRequest => new RbTimeRequest(r.U32(), r.U32()),
                RbMessageType.TimeResponse => new RbTimeResponse(r.U32(), r.U32(), r.U32()),
                RbMessageType.SetRbAttributes => RbSetAttributes.Read(ref r),
                _ => null,
            };
            if (message is null) return new RbUnknownMessage(rawType, fields.ToArray(), "type RB inconnu");
            r.ExpectEnd($"message RB {(RbMessageType)rawType}");
            return message;
        }
        catch (GmFormatException e)
        {
            return new RbUnknownMessage(rawType, fields.ToArray(), e.Message);
        }
    }
}

public sealed record RbSetJoinMode(bool Open) : RbMessage
{
    public override RbMessageType Type => RbMessageType.SetJoinMode;
    protected override void WriteFields(GmWriter w) => w.Bool(Open);
}

public sealed record RbTimeRequest(uint ClientTimeMs, uint RequestId) : RbMessage
{
    public override RbMessageType Type => RbMessageType.TimeRequest;
    protected override void WriteFields(GmWriter w) => w.U32(ClientTimeMs).U32(RequestId);

    public RbTimeResponse Answer(uint rbTimeMs) => new(ClientTimeMs, RequestId, rbTimeMs);
}

public sealed record RbTimeResponse(uint ClientTimeMs, uint RequestId, uint RbTimeMs) : RbMessage
{
    public override RbMessageType Type => RbMessageType.TimeResponse;
    protected override void WriteFields(GmWriter w) => w.U32(ClientTimeMs).U32(RequestId).U32(RbTimeMs);
}

public sealed record RbSetAttributes(IReadOnlyList<KeyValuePair<string, string>> Attributes) : RbMessage
{
    public override RbMessageType Type => RbMessageType.SetRbAttributes;

    internal static RbSetAttributes Read(ref GmReader r)
    {
        var count = r.I16();
        if (count < 0) throw new GmFormatException($"Nombre d'attributs RB négatif ({count}).");
        var list = new List<KeyValuePair<string, string>>(count);
        for (var i = 0; i < count; i++)
        {
            var key = r.String();
            list.Add(new KeyValuePair<string, string>(key, r.String()));
        }
        return new RbSetAttributes(list);
    }

    protected override void WriteFields(GmWriter w)
    {
        w.I16(checked((short)Attributes.Count));
        foreach (var (key, value) in Attributes) w.String(key).String(value);
    }

    public override string ToString() => $"RbSetAttributes {{ {string.Join(", ", Attributes.Select(a => $"{a.Key}={a.Value}"))} }}";
}

public sealed record RbUnknownMessage(sbyte RawType, byte[] Fields, string? Error = null) : RbMessage
{
    public override RbMessageType Type => (RbMessageType)RawType;
    protected override void WriteFields(GmWriter w) => w.Bytes(Fields);
    public override string ToString() => $"RbUnknownMessage {{ Type = {RawType}, Fields = {GmSystemMessage.Hex(Fields)}{(Error is null ? "" : $", Error = {Error}")} }}";
}
