// bci_link protocol: C# port of include/link/bci_link.h and src/link/bci_link.c.
// Plain C#, no Unity dependencies. Keep in step with the C header: the byte
// offsets in the comments below ARE the wire layout.
//
//   [A5 5A] [type] [seq] [payload] [crc16 LE] [0D 0A]
//
// Payload size = max(EEG payload, inference payload) and depends on the
// engine's N_OUTPUTS (tbci_build_config.h):
//   EEG       = 16 + 4 * 8            = 48
//   inference = 24 + 4 * N_OUTPUTS    = 48 for 6 outputs, 52 for 7, ...
// so a frame is 56 bytes up to 6 classes, 60 for 7, ... 64 for 8, ...
//
// AUTOMATIC DETECTION: BciLinkParser finds the engine's frame size from the
// frames it receives (CRC + stop bytes must match), locks it after a few good
// frames and applies it to BciLink, so Encode() then sends frames the engine
// accepts. Until then Encode() uses 56 bytes: send HELLO again when
// BciLinkParser.FrameSizeDetected fires. BciLink.Configure(N) forces a size.
//
// CRC16-CCITT (poly 0x1021, init 0xFFFF) over type, seq and payload.
// Multi-byte fields little-endian, floats IEEE-754 binary32.

using System;

namespace TinyBCI.Link
{
    public enum BciLinkType : byte
    {
        // client -> engine
        Hello = 0x01,
        [Obsolete("Renamed to Hello in bci_link.h")] Ack = 0x01,
        Trigger = 0x02,
        Ping = 0x03,

        // engine -> clients
        Status = 0x81,
        Eeg = 0x82,
        Inference = 0x83,
        TriggerEcho = 0x84,
        Log = 0x85,
        Pong = 0x86,
    }

    public enum BciLinkRole : byte { Presenter = 1, Collector = 2 }

    public enum BciEngineState : byte
    {
        Booting = 0,
        ConnectingHeadset,
        Stabilizing,
        Ready,
        Fault,
    }

    public struct BciLinkMessage
    {
        public BciLinkType Type;
        public byte Sequence;
        public byte[] Payload;   // BciLink.PayloadSize bytes
    }

    public struct BciLinkStatus
    {
        public BciEngineState State;   // 0
        public byte ClientCount;       // 1
        public uint SamplesReceived;   // 2
        public uint FramesDropped;     // 6
        public uint MaxTickUs;         // 10
        public ulong EngineTimeUs;     // 14
        public int LinkId;             // 22  -1 if the firmware doesn't report it
    }

    public struct BciLinkEeg            // one raw EEG CSV row (or part of it)
    {
        public uint SampleIndex;       // 0
        public ulong TimestampUs;      // 4
        public ushort TriggerValue;    // 12
        public byte FirstChannel;      // 14  index of Channels[0] within the sample
        public byte ChannelCount;      // 15  valid entries (1..8); larger samples span frames
        public float[] Channels;       // 16
    }

    public struct BciLinkInference
    {
        public ulong TimestampUs;      // 0
        public uint DeltaTimeUs;       // 8
        public ushort TrueLabel;       // 12  1-based
        public ushort PredictedLabel;  // 14  1-based
        public ushort RoundNumber;     // 16
        public byte ClassCount;        // 18  (19 reserved)
        public float Confidence;       // 20
        public float[] Probabilities;  // 24
    }

    public struct BciLinkTriggerEcho
    {
        public ushort Code;            // 0
        public ulong TimestampUs;      // 2
    }

    public struct BciLinkTimeSync      // PING (client -> engine) / PONG (engine -> client)
    {
        public ulong HostTimeUs;       // 0
        public ulong EngineTimeUs;     // 8
    }

    public static class BciLink
    {
        public const ushort ProtocolVersion = 1;

        public const int EegChannels = 8;
        public const int EegPayloadSize = 16 + 4 * EegChannels;   // 48
        public const int InferenceHeaderSize = 24;
        const int MaxSupportedClasses = 32;
        const int HeaderSize = 4;
        const int TrailerSize = 4;

        public const int MinFrameSize = HeaderSize + EegPayloadSize + TrailerSize;   // 56

        /// Largest frame any Configure() can produce (parser buffer size).
        public const int MaxFrameSize = HeaderSize + InferenceHeaderSize + 4 * MaxSupportedClasses + TrailerSize;

        /// N_OUTPUTS of the engine build. Default 6 = 48-byte payload, 56-byte frame.
        public static int MaxClasses { get; private set; }
        public static int PayloadSize { get; private set; }
        public static int FrameSize { get { return HeaderSize + PayloadSize + TrailerSize; } }
        static int CrcOffset { get { return HeaderSize + PayloadSize; } }

        public const byte StartByte0 = 0xA5, StartByte1 = 0x5A;
        public const byte StopByte0 = 0x0D, StopByte1 = 0x0A;

        // STATUS byte 22: bit 7 set = valid, bits 0-6 = link number
        // (0 = USB Link A, 1 = USB Link B, 2+ = TCP clients)
        public const int StatusLinkIdOffset = 22;
        public const byte LinkIdValid = 0x80;
        public const int LinkA = 0, LinkB = 1;

        static BciLink() { SetPayloadSize(EegPayloadSize); }

        /// True once a parser has detected the engine's frame size (or Configure was called).
        public static bool FrameSizeKnown { get; private set; }
        /// True only after Configure(): new parsers then use that size and skip detection.
        public static bool FrameSizeForced { get; private set; }

        /// Forces the size for an engine built with N_OUTPUTS = maxClasses (skips detection).
        public static void Configure(int maxClasses)
        {
            if (maxClasses < 1 || maxClasses > MaxSupportedClasses)
                throw new ArgumentOutOfRangeException("maxClasses", "1.." + MaxSupportedClasses);
            SetPayloadSize(Math.Max(EegPayloadSize, InferenceHeaderSize + 4 * maxClasses));
            FrameSizeKnown = true;
            FrameSizeForced = true;
        }

        /// Frame sizes an engine can produce: 56, 60, 64 ... MaxFrameSize.
        public static bool IsCandidateFrameSize(int size)
        {
            int payload = size - HeaderSize - TrailerSize;
            return payload >= EegPayloadSize && size <= MaxFrameSize && (payload - InferenceHeaderSize) % 4 == 0;
        }

        internal static void ApplyDetectedFrameSize(int frameSize)
        {
            SetPayloadSize(frameSize - HeaderSize - TrailerSize);
            FrameSizeKnown = true;
        }

        internal static void ForgetFrameSize() { FrameSizeKnown = false; }

        static void SetPayloadSize(int payloadSize)
        {
            PayloadSize = payloadSize;
            // A 48-byte payload holds up to 6 classes; larger payloads exactly (payload - 24) / 4
            MaxClasses = (payloadSize - InferenceHeaderSize) / 4;
        }

        // --- framing

        public static byte[] Encode(BciLinkType type, byte sequence, byte[] payload)
        {
            var frame = new byte[FrameSize];
            frame[0] = StartByte0;
            frame[1] = StartByte1;
            frame[2] = (byte)type;
            frame[3] = sequence;
            if (payload != null) Buffer.BlockCopy(payload, 0, frame, HeaderSize, Math.Min(payload.Length, PayloadSize));
            PutU16(frame, CrcOffset, Crc16(frame, 2, CrcOffset - 2));
            frame[CrcOffset + 2] = StopByte0;
            frame[CrcOffset + 3] = StopByte1;
            return frame;
        }

        public static bool TryDecode(byte[] frame, int offset, out BciLinkMessage message)
        {
            return TryDecode(frame, offset, FrameSize, out message);
        }

        /// Decodes assuming a given frame size (used by the parser while detecting).
        public static bool TryDecode(byte[] frame, int offset, int frameSize, out BciLinkMessage message)
        {
            message = default(BciLinkMessage);
            int payloadSize = frameSize - HeaderSize - TrailerSize;
            int crcOffset = HeaderSize + payloadSize;
            if (frame == null || payloadSize <= 0 || frame.Length - offset < frameSize) return false;
            if (frame[offset] != StartByte0 || frame[offset + 1] != StartByte1) return false;
            if (frame[offset + frameSize - 2] != StopByte0 || frame[offset + frameSize - 1] != StopByte1) return false;
            if (GetU16(frame, offset + crcOffset) != Crc16(frame, offset + 2, crcOffset - 2)) return false;

            var payload = new byte[payloadSize];
            Buffer.BlockCopy(frame, offset + HeaderSize, payload, 0, payloadSize);
            message = new BciLinkMessage
            {
                Type = (BciLinkType)frame[offset + 2],
                Sequence = frame[offset + 3],
                Payload = payload,
            };
            return true;
        }

        // --- builders (client -> engine)

        public static byte[] HelloPayload(BciLinkRole role)
        {
            var p = new byte[PayloadSize];
            PutU16(p, 0, ProtocolVersion);
            p[2] = (byte)role;
            return p;
        }

        [Obsolete("Renamed to HelloPayload in bci_link.h")]
        public static byte[] AckPayload(BciLinkRole role) { return HelloPayload(role); }

        public static byte[] TriggerPayload(ushort code)
        {
            var p = new byte[PayloadSize];
            PutU16(p, 0, code);
            return p;
        }

        /// PING: the engine answers with a PONG carrying this hostTimeUs and its own clock.
        public static byte[] PingPayload(ulong hostTimeUs)
        {
            var p = new byte[PayloadSize];
            PutU64(p, 0, hostTimeUs);
            return p;
        }

        // --- readers (engine -> client)

        public static BciLinkStatus ReadStatus(byte[] p)
        {
            byte linkId = p[StatusLinkIdOffset];
            return new BciLinkStatus
            {
                State = (BciEngineState)p[0],
                ClientCount = p[1],
                SamplesReceived = GetU32(p, 2),
                FramesDropped = GetU32(p, 6),
                MaxTickUs = GetU32(p, 10),
                EngineTimeUs = GetU64(p, 14),
                LinkId = (linkId & LinkIdValid) != 0 ? linkId & 0x7F : -1,
            };
        }

        public static BciLinkEeg ReadEeg(byte[] p)
        {
            byte count = Math.Min(p[15], (byte)EegChannels);
            var result = new BciLinkEeg
            {
                SampleIndex = GetU32(p, 0),
                TimestampUs = GetU64(p, 4),
                TriggerValue = GetU16(p, 12),
                FirstChannel = p[14],
                ChannelCount = count,
                Channels = new float[count],
            };
            for (int i = 0; i < count; i++) result.Channels[i] = GetF32(p, 16 + 4 * i);
            return result;
        }

        public static BciLinkInference ReadInference(byte[] p)
        {
            int fit = (p.Length - InferenceHeaderSize) / 4;   // never read past the payload
            byte count = (byte)Math.Min(Math.Min(p[18], MaxClasses), fit);
            var result = new BciLinkInference
            {
                TimestampUs = GetU64(p, 0),
                DeltaTimeUs = GetU32(p, 8),
                TrueLabel = GetU16(p, 12),
                PredictedLabel = GetU16(p, 14),
                RoundNumber = GetU16(p, 16),
                ClassCount = count,
                Confidence = GetF32(p, 20),
                Probabilities = new float[count],
            };
            for (int i = 0; i < count; i++) result.Probabilities[i] = GetF32(p, InferenceHeaderSize + 4 * i);
            return result;
        }

        public static BciLinkTriggerEcho ReadTriggerEcho(byte[] p)
        {
            return new BciLinkTriggerEcho { Code = GetU16(p, 0), TimestampUs = GetU64(p, 2) };
        }

        public static BciLinkTimeSync ReadTimeSync(byte[] p)
        {
            return new BciLinkTimeSync { HostTimeUs = GetU64(p, 0), EngineTimeUs = GetU64(p, 8) };
        }

        public static string ReadLog(byte[] p)
        {
            int length = Math.Min((int)p[0], p.Length - 1);
            return System.Text.Encoding.ASCII.GetString(p, 1, length);
        }

        public static string StateName(BciEngineState state)
        {
            switch (state)
            {
                case BciEngineState.Booting: return "booting";
                case BciEngineState.ConnectingHeadset: return "connecting to headset";
                case BciEngineState.Stabilizing: return "filters settling";
                case BciEngineState.Ready: return "ready";
                case BciEngineState.Fault: return "FAULT (see its debug port)";
                default: return "unknown state";
            }
        }

        // --- little-endian helpers

        public static void PutU16(byte[] b, int o, ushort v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); }
        public static void PutU32(byte[] b, int o, uint v)
        {
            b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24);
        }
        public static void PutU64(byte[] b, int o, ulong v) { PutU32(b, o, (uint)v); PutU32(b, o + 4, (uint)(v >> 32)); }

        public static ushort GetU16(byte[] b, int o) { return (ushort)(b[o] | (b[o + 1] << 8)); }
        public static uint GetU32(byte[] b, int o)
        {
            return (uint)b[o] | ((uint)b[o + 1] << 8) | ((uint)b[o + 2] << 16) | ((uint)b[o + 3] << 24);
        }
        public static ulong GetU64(byte[] b, int o) { return GetU32(b, o) | ((ulong)GetU32(b, o + 4) << 32); }

        public static float GetF32(byte[] b, int o)
        {
            if (BitConverter.IsLittleEndian) return BitConverter.ToSingle(b, o);
            var tmp = new[] { b[o + 3], b[o + 2], b[o + 1], b[o] };
            return BitConverter.ToSingle(tmp, 0);
        }

        static ushort Crc16(byte[] data, int offset, int length)
        {
            ushort crc = 0xFFFF;
            for (int i = 0; i < length; i++)
            {
                crc ^= (ushort)(data[offset + i] << 8);
                for (int bit = 0; bit < 8; bit++)
                    crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
            }
            return crc;
        }
    }

    /// Stream parser: feed bytes one at a time; resyncs after corruption.
    /// Same rules as the C parser, plus automatic frame-size detection:
    /// until the size is locked, every candidate size (56, 60, 64 ...) is tried
    /// as bytes arrive; a frame counts only if its stop bytes AND CRC match.
    /// After LockAfter good frames of one size, that size is applied to BciLink.
    /// If frames keep failing after that (engine reflashed with another N_OUTPUTS),
    /// detection starts again.
    public sealed class BciLinkParser
    {
        const int LockAfter = 3;          // consecutive good frames of one size
        const int RedetectAfter = 8;      // consecutive rejected frames once locked

        readonly byte[] buffer = new byte[BciLink.MaxFrameSize];
        int count;
        int lockedSize;                   // 0 = still detecting
        int candidateSize;
        int candidateStreak;
        int rejectStreak;

        public int RejectedFrames { get; private set; }
        /// Detected frame size in bytes, 0 while detecting.
        public int FrameSize { get { return lockedSize; } }

        /// Fired once the frame size is locked (and again after a re-detection).
        /// Send HELLO again here: one sent before detection may have had the wrong size.
        public event Action<int> FrameSizeDetected;

        public BciLinkParser()
        {
            // Configure() was called: trust it, no detection
            if (BciLink.FrameSizeForced) lockedSize = BciLink.FrameSize;
        }

        public void Reset()
        {
            count = 0;
            RejectedFrames = 0;
            candidateSize = 0;
            candidateStreak = 0;
            rejectStreak = 0;
        }

        public bool Push(byte value, out BciLinkMessage message)
        {
            message = default(BciLinkMessage);
            if (count >= buffer.Length) Resynchronize();
            buffer[count++] = value;

            while (count > 0)
            {
                if (buffer[0] != BciLink.StartByte0) { Resynchronize(); continue; }
                if (count >= 2 && buffer[1] != BciLink.StartByte1) { Resynchronize(); continue; }

                if (lockedSize > 0)
                {
                    if (count < lockedSize) return false;
                    if (BciLink.TryDecode(buffer, 0, lockedSize, out message))
                    {
                        rejectStreak = 0;
                        Consume(lockedSize);
                        return true;
                    }
                    RejectedFrames++;
                    if (++rejectStreak >= RedetectAfter) StartDetection();
                    Resynchronize();
                    continue;
                }

                // Detecting: try every candidate size that fits in the buffer
                // (after a resync the buffer may already hold one or more whole frames)
                int size;
                if (TryFindFrameInBuffer(out size, out message))
                {
                    NoteGoodFrame(size);
                    Consume(size);
                    return true;
                }
                if (count < BciLink.MaxFrameSize) return false;   // a larger size may still fit

                RejectedFrames++;
                Resynchronize();
            }
            return false;
        }

        bool TryFindFrameInBuffer(out int size, out BciLinkMessage message)
        {
            message = default(BciLinkMessage);
            for (size = BciLink.MinFrameSize; size <= count; size += 4)
                if (BciLink.IsCandidateFrameSize(size) && BciLink.TryDecode(buffer, 0, size, out message))
                    return true;
            size = 0;
            return false;
        }

        void NoteGoodFrame(int size)
        {
            if (size == candidateSize) candidateStreak++;
            else { candidateSize = size; candidateStreak = 1; }

            if (candidateStreak >= LockAfter)
            {
                lockedSize = size;
                rejectStreak = 0;
                BciLink.ApplyDetectedFrameSize(size);
                if (FrameSizeDetected != null) FrameSizeDetected(size);
            }
        }

        void StartDetection()
        {
            lockedSize = 0;
            candidateSize = 0;
            candidateStreak = 0;
            rejectStreak = 0;
            BciLink.ForgetFrameSize();
        }

        void Consume(int n)
        {
            count -= n;
            if (count > 0) Buffer.BlockCopy(buffer, n, buffer, 0, count);
        }

        // Drop the first byte and slide to the next possible start byte.
        void Resynchronize()
        {
            int next = 1;
            while (next < count && buffer[next] != BciLink.StartByte0) next++;
            count -= next;
            Buffer.BlockCopy(buffer, next, buffer, 0, count);
        }
    }
}