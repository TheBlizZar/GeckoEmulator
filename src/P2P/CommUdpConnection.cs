using System.Buffers.Binary;

namespace GeckoEmulator.P2P;

public enum CommUdpState
{
    Dead = 0,
    Idle = 1,
    Connecting = 2,
    Listening = 3,
    Open = 4,
    Closed = 5,
}

public sealed class CommUdpOptions
{
    public static CommUdpOptions Default { get; } = new();

    public int MaxPayload { get; init; } = 1240;

    public int MaxQueuedReliable { get; init; } = 512;

    public int SendWindowBytes { get; init; } = 0x800;

    public int WindowProbeMs { get; init; } = 250;

    public bool PackMessages { get; init; }

    public int MaxBatch { get; init; } = 8;

    public int RedundancyBytes { get; init; } = 0x40;

    public int InitIntervalMs { get; init; } = 1000;

    public int AckDelayMs { get; init; }

    public int KeepAliveMs { get; init; } = 2500;

    public int AckBytesThreshold { get; init; } = 0x800;

    public int IdleTimeoutMs { get; init; } = 120_000;

    public int ConnectTimeoutMs { get; init; }

    public int InitialRtoMs { get; init; } = 250;
    public int MinRtoMs { get; init; } = 100;
    public int MaxRtoMs { get; init; } = 2000;

    public int NakMinIntervalMs { get; init; } = 20;

    public int NakResendGuardMs { get; init; } = 50;

    public bool OpenOnInit { get; init; } = true;

    public bool PokeWhileListening { get; init; }

    public uint ClientIdent { get; init; }
}

public sealed class CommUdpStats
{
    public long FramesIn { get; internal set; }
    public long FramesOut { get; internal set; }
    public long BytesIn { get; internal set; }
    public long BytesOut { get; internal set; }
    public long Malformed { get; internal set; }
    public long Ignored { get; internal set; }
    public long IdentMismatch { get; internal set; }
    public long PackedFramesIn { get; internal set; }
    public long PackedFramesOut { get; internal set; }
    public long ReliableReceived { get; internal set; }
    public long Duplicates { get; internal set; }
    public long Gaps { get; internal set; }
    public long NaksSent { get; internal set; }
    public long NaksSuppressed { get; internal set; }
    public long NaksReceived { get; internal set; }
    public long UnreliableReceived { get; internal set; }
    public long UnreliableLost { get; internal set; }
    public long ReliableQueued { get; internal set; }
    public long ReliableAcked { get; internal set; }
    public long Retransmissions { get; internal set; }
    public long RetransmitTimeouts { get; internal set; }
    public long GoBackN { get; internal set; }
    public long UnreliableSent { get; internal set; }
    public long AcksSent { get; internal set; }
    public long SendRejected { get; internal set; }

    public override string ToString() =>
        $"in {FramesIn} trames/{BytesIn} o, out {FramesOut}/{BytesOut} o ; fiables reçus {ReliableReceived} " +
        $"(doublons {Duplicates}, trous {Gaps}, NAK envoyés {NaksSent}) ; fiables envoyés {ReliableQueued} " +
        $"(acquittés {ReliableAcked}, renvois {Retransmissions}, expirations {RetransmitTimeouts}, NAK reçus {NaksReceived}) ; " +
        $"non fiables reçus {UnreliableReceived} (perdus {UnreliableLost}), envoyés {UnreliableSent} ; acks seuls {AcksSent}";
}

public sealed class CommUdpConnection
{
    private sealed class OutEntry(uint seq, byte[] body)
    {
        public uint Seq { get; } = seq;
        public byte[] Body { get; } = body;
        public long LastSentMs { get; set; }
        public int SendCount { get; set; }
    }

    private const uint FirstRedundancyLimit = 0x20000000;

    private readonly CommUdpOptions _opt;
    private readonly Action<byte[]> _output;

    private readonly List<OutEntry> _queue = new();
    private int _sendPos;
    private uint _sndSeq, _unrelSeq, _rcvSeq, _unrelExpected;

    private uint _ackedRcvSeq;
    private bool _reAck;
    private long _ackPendingSinceMs;
    private int _rcvBytesSinceAck;

    private long _lastSendMs, _lastRecvMs, _stateSinceMs;
    private uint _redundancyLimit = FirstRedundancyLimit;

    private double _srtt = -1, _rttVar;
    private int _rtoMs, _backoff = 1;

    private long _lastNakSentMs = long.MinValue / 2, _lastGoBackMs = long.MinValue / 2;
    private uint _lastNakSentSeq, _lastGoBackAck;

    public CommUdpConnection(Action<byte[]> output, CommUdpOptions? options = null)
    {
        _output = output ?? throw new ArgumentNullException(nameof(output));
        _opt = options ?? CommUdpOptions.Default;
        ResetSequences();
    }

    public string Name { get; init; } = "commudp";

    public CommUdpOptions Options => _opt;
    public CommUdpState State { get; private set; } = CommUdpState.Idle;

    public uint? ConnIdent { get; private set; }

    public uint PeerClientIdent { get; private set; }

    public CommUdpStats Stats { get; } = new();

    public Action<byte[], bool>? PayloadReceived { get; set; }

    public Action<CommUdpState, CommUdpState>? StateChanged { get; set; }

    public uint NextSendSeq => _sndSeq;
    public uint NextReceiveSeq => _rcvSeq;
    public int QueuedReliable => _queue.Count;
    public int UnsentReliable => _queue.Count - _sendPos;
    public int CurrentRtoMs => Math.Min(_opt.MaxRtoMs, _rtoMs * _backoff);
    public long LastReceiveMs => _lastRecvMs;
    public long LastSendMs => _lastSendMs;

    public void Listen(long nowMs, uint? connIdent = null)
    {
        ResetSequences();
        ConnIdent = connIdent;
        _lastRecvMs = nowMs;
        _lastSendMs = nowMs - _opt.InitIntervalMs - 1;
        SetState(CommUdpState.Listening, nowMs);
    }

    public void Connect(uint connIdent, long nowMs)
    {
        ResetSequences();
        ConnIdent = connIdent;
        _lastRecvMs = nowMs;
        _lastSendMs = nowMs - _opt.InitIntervalMs - 1;
        SetState(CommUdpState.Connecting, nowMs);
        Emit(CommUdpFrame.Init(connIdent, _opt.ClientIdent), nowMs);
    }

    public void Disconnect(long nowMs)
    {
        if (State == CommUdpState.Open && ConnIdent is uint ident)
            Emit(CommUdpFrame.Disc(ident), nowMs);
        if (State != CommUdpState.Closed)
            SetState(CommUdpState.Closed, nowMs);
    }

    private void ResetSequences()
    {
        _queue.Clear();
        _sendPos = 0;
        _sndSeq = CommUdpFrame.SeqReliableFirst;
        _unrelSeq = CommUdpFrame.SeqUnreliableFirst;
        _rcvSeq = CommUdpFrame.SeqReliableFirst;
        _unrelExpected = CommUdpFrame.SeqUnreliableFirst;
        _ackedRcvSeq = _rcvSeq;
        _reAck = false;
        _rcvBytesSinceAck = 0;
        _redundancyLimit = FirstRedundancyLimit;
        _srtt = -1;
        _rttVar = 0;
        _rtoMs = _opt.InitialRtoMs;
        _backoff = 1;
    }

    private void SetState(CommUdpState state, long nowMs)
    {
        var old = State;
        if (old == state) return;
        State = state;
        _stateSinceMs = nowMs;
        Log.Debug("commudp", $"{Name} : {old} → {state}" + (ConnIdent is uint id ? $" (ident 0x{id:x8})" : ""));
        StateChanged?.Invoke(old, state);
    }

    public bool SendReliable(ReadOnlySpan<byte> payload, long nowMs)
    {
        if (payload.Length == 0 || payload.Length > _opt.MaxPayload ||
            State is not (CommUdpState.Open or CommUdpState.Connecting or CommUdpState.Listening) ||
            _queue.Count >= _opt.MaxQueuedReliable)
        {
            Stats.SendRejected++;
            return false;
        }

        _queue.Add(new OutEntry(_sndSeq++, payload.ToArray()));
        Stats.ReliableQueued++;
        TrySendPending(nowMs);
        return true;
    }

    public bool SendUnreliable(ReadOnlySpan<byte> payload, long nowMs)
    {
        if (payload.Length == 0 || payload.Length > _opt.MaxPayload || State != CommUdpState.Open)
        {
            Stats.SendRejected++;
            return false;
        }

        Emit(new CommUdpFrame(_unrelSeq, _rcvSeq - 1, payload.ToArray()), nowMs);
        _unrelSeq = _unrelSeq >= 0xFF ? CommUdpFrame.SeqUnreliableFirst : _unrelSeq + 1;
        Stats.UnreliableSent++;
        return true;
    }

    private void TrySendPending(long nowMs)
    {
        if (State != CommUdpState.Open || _sendPos >= _queue.Count) return;

        var inFlight = 0;
        for (var i = 0; i < _sendPos; i++) inFlight += _queue[i].Body.Length;
        var budget = _opt.SendWindowBytes - inFlight;
        if (budget < 0x100 && nowMs - _lastSendMs > _opt.WindowProbeMs) budget = 0x100;

        while (budget > 0 && _sendPos < _queue.Count)
        {
            var start = _sendPos;
            if (_opt.PackMessages)
            {
                var room = Math.Min(_opt.MaxPayload, budget);
                var count = 0;
                while (room > 0 && _sendPos < _queue.Count)
                {
                    var e = _queue[_sendPos];
                    room -= e.Body.Length + 1;
                    if (count > 0 && room <= 0) break;
                    _sendPos++;
                    count++;
                    if (e.Body.Length > CommUdpFrame.MaxPackedLength || count >= Math.Min(_opt.MaxBatch, 16)) break;
                }
            }
            else
            {
                _sendPos++;
            }

            var newest = _sendPos - 1;
            var head = _queue[newest];
            var parts = new List<byte[]> { head.Body };
            var bodyLength = head.Body.Length;
            for (var i = newest - 1; i >= start; i--)
            {
                parts.Add(_queue[i].Body);
                bodyLength += _queue[i].Body.Length + 1;
            }

            var oldestIncluded = start;
            if (_opt.PackMessages && _opt.RedundancyBytes > 0)
            {
                var idx = start;
                while (idx > 0 && parts.Count < 16)
                {
                    var packedSeq = head.Seq | ((uint)(parts.Count - 1) << CommUdpFrame.MultiShift);
                    if (packedSeq > _redundancyLimit) break;
                    idx--;
                    var e = _queue[idx];
                    if (e.Body.Length > CommUdpFrame.MaxPackedLength) break;
                    if (bodyLength + e.Body.Length + 1 > _opt.RedundancyBytes) break;
                    parts.Add(e.Body);
                    bodyLength += e.Body.Length + 1;
                    oldestIncluded = idx;
                }
                _redundancyLimit = idx == 0
                    ? FirstRedundancyLimit
                    : _redundancyLimit < 0x80000000 ? _redundancyLimit * 2 : 0xF0000000;
            }

            var ack = _rcvSeq - 1;
            var frame = parts.Count == 1
                ? new CommUdpFrame(head.Seq, ack, head.Body)
                : CommUdpFrame.BuildPacked(head.Seq, ack, parts);
            if (parts.Count > 1) Stats.PackedFramesOut++;
            Emit(frame, nowMs);
            NoteAckSent();

            for (var i = oldestIncluded; i <= newest; i++)
            {
                var e = _queue[i];
                if (e.SendCount > 0) Stats.Retransmissions++;
                e.SendCount++;
                e.LastSentMs = nowMs;
            }
            budget -= frame.Body.Length;
        }
    }

    private void SendAckOnly(long nowMs)
    {
        var seq = _queue.Count > 0 ? _queue[0].Seq : _sndSeq;
        Emit(CommUdpFrame.AckOnly(seq, _rcvSeq - 1), nowMs);
        NoteAckSent();
        Stats.AcksSent++;
    }

    private void SendNak(long nowMs)
    {
        if (_lastNakSentSeq == _rcvSeq && nowMs - _lastNakSentMs < _opt.NakMinIntervalMs)
        {
            Stats.NaksSuppressed++;
            return;
        }
        Emit(CommUdpFrame.Nak(_rcvSeq), nowMs);
        _lastNakSentSeq = _rcvSeq;
        _lastNakSentMs = nowMs;
        NoteAckSent();
        Stats.NaksSent++;
    }

    private void NoteAckSent()
    {
        _ackedRcvSeq = _rcvSeq;
        _reAck = false;
        _rcvBytesSinceAck = 0;
    }

    private bool AckPending => _ackedRcvSeq != _rcvSeq || _reAck;

    private void NoteAckDue(long nowMs)
    {
        if (!AckPending) _ackPendingSinceMs = nowMs;
    }

    private void Emit(CommUdpFrame frame, long nowMs)
    {
        var data = frame.Encode();
        _lastSendMs = nowMs;
        Stats.FramesOut++;
        Stats.BytesOut += data.Length;
        if (Log.Min <= LogLevel.Trace) Log.Trace("commudp", $"{Name} => {frame}");
        _output(data);
    }

    public void HandleFrame(ReadOnlySpan<byte> data, long nowMs)
    {
        if (!CommUdpFrame.TryParse(data, out var frame))
        {
            Stats.Malformed++;
            return;
        }
        Stats.FramesIn++;
        Stats.BytesIn += data.Length;
        if (Log.Min <= LogLevel.Trace) Log.Trace("commudp", $"{Name} <= {frame}");

        if (State is CommUdpState.Dead or CommUdpState.Idle or CommUdpState.Closed)
        {
            Stats.Ignored++;
            return;
        }

        switch (frame.Kind)
        {
            case CommUdpKind.Init:
            case CommUdpKind.Poke:
                OnInitOrPoke(frame, nowMs);
                break;
            case CommUdpKind.Conn:
                OnConn(frame, nowMs);
                break;
            case CommUdpKind.Disc:
                OnDisc(frame, nowMs);
                break;
            case CommUdpKind.Nak:
                OnNak(frame, nowMs);
                break;
            case CommUdpKind.Unreliable:
            case CommUdpKind.Reliable:
            case CommUdpKind.Ack:
                OnData(frame, nowMs);
                break;
            default:
                Stats.Ignored++;
                break;
        }
    }

    private bool AcceptIdent(CommUdpFrame frame)
    {
        if (ConnIdent is null)
        {
            if (State != CommUdpState.Listening)
            {
                Stats.Ignored++;
                return false;
            }
            ConnIdent = frame.Ack;
            Log.Debug("commudp", $"{Name} : ident appris 0x{frame.Ack:x8}");
            return true;
        }
        if (frame.Ack == ConnIdent) return true;
        Stats.IdentMismatch++;
        return false;
    }

    private void OnInitOrPoke(CommUdpFrame frame, long nowMs)
    {
        if (!AcceptIdent(frame)) return;
        _lastRecvMs = nowMs;
        if (frame.Body.Length >= 4) PeerClientIdent = BinaryPrimitives.ReadUInt32BigEndian(frame.Body);

        Emit(CommUdpFrame.Conn(ConnIdent!.Value), nowMs);

        if (State == CommUdpState.Listening)
            SetState(_opt.OpenOnInit ? CommUdpState.Open : CommUdpState.Connecting, nowMs);
        else if (State == CommUdpState.Connecting && _opt.OpenOnInit)
            SetState(CommUdpState.Open, nowMs);
        TrySendPending(nowMs);
    }

    private void OnConn(CommUdpFrame frame, long nowMs)
    {
        if (!AcceptIdent(frame)) return;
        _lastRecvMs = nowMs;
        if (State is CommUdpState.Listening or CommUdpState.Connecting)
            SetState(CommUdpState.Open, nowMs);
        TrySendPending(nowMs);
    }

    private void OnDisc(CommUdpFrame frame, long nowMs)
    {
        if (ConnIdent is null || frame.Ack != ConnIdent)
        {
            Stats.IdentMismatch++;
            return;
        }
        _lastRecvMs = nowMs;
        if (State is CommUdpState.Open or CommUdpState.Connecting)
            SetState(CommUdpState.Closed, nowMs);
    }

    private void OnNak(CommUdpFrame frame, long nowMs)
    {
        if (State != CommUdpState.Open)
        {
            Stats.Ignored++;
            return;
        }
        _lastRecvMs = nowMs;
        Stats.NaksReceived++;

        ProcessAck(frame.Ack - 1, nowMs);
        if (_sendPos == 0) return;
        if (frame.Ack == _lastGoBackAck && nowMs - _lastGoBackMs < _opt.NakResendGuardMs) return;

        _lastGoBackAck = frame.Ack;
        _lastGoBackMs = nowMs;
        Log.Debug("commudp", $"{Name} : NAK reçu (attend 0x{frame.Ack:x}), renvoi depuis 0x{_queue[0].Seq:x}");
        Stats.GoBackN++;
        _sendPos = 0;
        TrySendPending(nowMs);
    }

    private void OnData(CommUdpFrame frame, long nowMs)
    {
        if (State == CommUdpState.Listening)
        {
            Stats.Ignored++;
            return;
        }
        if (State == CommUdpState.Connecting) SetState(CommUdpState.Open, nowMs);
        if (State != CommUdpState.Open) return;
        _lastRecvMs = nowMs;

        if (frame.MultiCount > 0)
        {
            if (!frame.TryUnpack(out var messages))
            {
                Stats.Malformed++;
                return;
            }
            Stats.PackedFramesIn++;
            foreach (var m in messages)
            {
                ProcessAck(frame.Ack, nowMs);
                if (ProcessMessage(m.Seq, m.Body, nowMs) < 0 || State != CommUdpState.Open) break;
            }
        }
        else
        {
            ProcessAck(frame.Ack, nowMs);
            ProcessMessage(frame.Seq, frame.Body, nowMs);
        }
    }

    private void ProcessAck(uint ack, long nowMs)
    {
        var freed = 0;
        while (freed < _queue.Count)
        {
            var e = _queue[freed];
            if (e.SendCount == 0 || ack < e.Seq) break;
            if (e.SendCount == 1) SampleRtt(nowMs - e.LastSentMs);
            freed++;
        }
        if (freed == 0) return;

        _queue.RemoveRange(0, freed);
        _sendPos = Math.Max(0, _sendPos - freed);
        _backoff = 1;
        Stats.ReliableAcked += freed;
    }

    private void SampleRtt(long sampleMs)
    {
        var s = Math.Max(0, sampleMs);
        if (_srtt < 0)
        {
            _srtt = s;
            _rttVar = s / 2.0;
        }
        else
        {
            _rttVar = 0.75 * _rttVar + 0.25 * Math.Abs(_srtt - s);
            _srtt = 0.875 * _srtt + 0.125 * s;
        }
        _rtoMs = (int)Math.Clamp(_srtt + 4 * _rttVar, _opt.MinRtoMs, _opt.MaxRtoMs);
    }

    private int ProcessMessage(uint seq, byte[] body, long nowMs)
    {
        if (seq is >= CommUdpFrame.SeqUnreliableFirst and < CommUdpFrame.SeqReliableFirst)
        {
            var d = (seq - _unrelExpected) & 0x7F;
            if (seq > _unrelExpected || d < 0x20) Stats.UnreliableLost += d;
            _unrelExpected = seq + 1 >= 0x100 ? seq + 1 - 0x80 : seq + 1;
            if (body.Length == 0)
            {
                Stats.Ignored++;
                return 0;
            }
            Stats.UnreliableReceived++;
            Deliver(body, reliable: false);
            return 1;
        }

        if (seq < CommUdpFrame.SeqReliableFirst)
        {
            Stats.Ignored++;
            return 0;
        }
        if (seq < _rcvSeq)
        {
            if (body.Length > 0)
            {
                Stats.Duplicates++;
                NoteAckDue(nowMs);
                _reAck = true;
            }
            return 0;
        }
        if (seq > _rcvSeq)
        {
            Stats.Gaps++;
            SendNak(nowMs);
            return -1;
        }
        if (body.Length == 0) return 0;

        NoteAckDue(nowMs);
        _rcvSeq++;
        _rcvBytesSinceAck += body.Length;
        Stats.ReliableReceived++;
        Deliver(body, reliable: true);
        return 1;
    }

    private void Deliver(byte[] body, bool reliable)
    {
        try
        {
            PayloadReceived?.Invoke(body, reliable);
        }
        catch (Exception e)
        {
            Log.Error("commudp", $"{Name} : erreur du gestionnaire de réception : {e}");
        }
    }

    public void Tick(long nowMs)
    {
        switch (State)
        {
            case CommUdpState.Connecting:
                if (ConnIdent is uint ident && nowMs - _lastSendMs > _opt.InitIntervalMs)
                    Emit(CommUdpFrame.Init(ident, _opt.ClientIdent), nowMs);
                CheckConnectTimeout(nowMs);
                break;

            case CommUdpState.Listening:
                if (_opt.PokeWhileListening && ConnIdent is uint pokeIdent && nowMs - _lastSendMs > _opt.InitIntervalMs)
                    Emit(CommUdpFrame.Poke(pokeIdent, _opt.ClientIdent), nowMs);
                CheckConnectTimeout(nowMs);
                break;

            case CommUdpState.Open:
                TickOpen(nowMs);
                break;
        }
    }

    private void CheckConnectTimeout(long nowMs)
    {
        if (_opt.ConnectTimeoutMs > 0 && nowMs - _stateSinceMs > _opt.ConnectTimeoutMs)
        {
            Log.Debug("commudp", $"{Name} : pas de connexion après {_opt.ConnectTimeoutMs} ms");
            SetState(CommUdpState.Closed, nowMs);
        }
    }

    private void TickOpen(long nowMs)
    {
        TrySendPending(nowMs);

        if (_sendPos > 0 && nowMs - _queue[0].LastSentMs >= CurrentRtoMs)
        {
            Stats.RetransmitTimeouts++;
            _backoff = Math.Min(_backoff * 2, 64);
            _sendPos = 0;
            TrySendPending(nowMs);
        }

        if ((AckPending && nowMs - _ackPendingSinceMs >= _opt.AckDelayMs) ||
            (AckPending && _rcvBytesSinceAck >= _opt.AckBytesThreshold) ||
            nowMs - _lastSendMs > _opt.KeepAliveMs)
            SendAckOnly(nowMs);

        if (nowMs - _lastRecvMs > _opt.IdleTimeoutMs)
        {
            Log.Debug("commudp", $"{Name} : rien reçu depuis {nowMs - _lastRecvMs} ms, DISC");
            if (ConnIdent is uint ident) Emit(CommUdpFrame.Disc(ident), nowMs);
            SetState(CommUdpState.Closed, nowMs);
        }
    }
}
