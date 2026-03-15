using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

/// <summary>
/// Decodes raw BLE byte arrays from the Polar H10 into structured data.
/// All UUID strings include curly braces to match the format returned by BLE4Unity.dll.
/// </summary>
public static class PolarDecoder
{
    // ── BLE UUIDs ──────────────────────────────────────────────────────

    public const string HR_SERVICE     = "{0000180d-0000-1000-8000-00805f9b34fb}";
    public const string HR_MEASUREMENT = "{00002a37-0000-1000-8000-00805f9b34fb}";

    public const string PMD_SERVICE = "{fb005c80-02e7-f387-1cad-8acd2d8df0c8}";
    public const string PMD_CONTROL = "{fb005c81-02e7-f387-1cad-8acd2d8df0c8}";
    public const string PMD_DATA    = "{fb005c82-02e7-f387-1cad-8acd2d8df0c8}";

    // ── Write commands ─────────────────────────────────────────────────

    public static readonly byte[] START_ECG = { 0x02, 0x00, 0x00, 0x01, 0x82, 0x00, 0x01, 0x01, 0x0E, 0x00 };
    public static readonly byte[] START_ACC = { 0x02, 0x02, 0x00, 0x01, 0xC8, 0x00, 0x01, 0x01, 0x10, 0x00, 0x02, 0x01, 0x08, 0x00 };
    public static readonly byte[] STOP_ECG  = { 0x03, 0x00 };
    public static readonly byte[] STOP_ACC  = { 0x03, 0x02 };

    public const int ECG_SAMPLE_RATE = 130;
    public const int ACC_SAMPLE_RATE = 200;

    // ── Heart Rate ─────────────────────────────────────────────────────

    public struct HeartRatePacket
    {
        public DateTime Timestamp;
        public int HeartRate;
        public bool SensorContact;
        public bool ContactSupported;
        public int? EnergyExpended;
        public List<int> RRIntervalsMs;
    }

    /// <summary>
    /// Decodes a standard BLE Heart Rate Measurement characteristic value.
    /// Flags byte determines field layout: 8/16-bit HR, energy, RR intervals.
    /// RR intervals are converted from 1/1024 s to milliseconds.
    /// </summary>
    public static HeartRatePacket DecodeHeartRate(byte[] data)
    {
        var pkt = new HeartRatePacket { Timestamp = DateTime.Now, RRIntervalsMs = new List<int>() };
        if (data == null || data.Length < 2) return pkt;

        int flags = data[0];
        int offset = 1;
        bool is16Bit = (flags & 0x01) != 0;
        pkt.ContactSupported = (flags & 0x04) != 0;
        pkt.SensorContact = pkt.ContactSupported && (flags & 0x02) != 0;
        bool hasEnergy = (flags & 0x08) != 0;
        bool hasRR = (flags & 0x10) != 0;

        if (is16Bit) { pkt.HeartRate = BitConverter.ToUInt16(data, offset); offset += 2; }
        else { pkt.HeartRate = data[offset++]; }

        if (hasEnergy && offset + 1 < data.Length) { pkt.EnergyExpended = BitConverter.ToUInt16(data, offset); offset += 2; }

        if (hasRR)
        {
            while (offset + 1 < data.Length)
            {
                int rr = BitConverter.ToUInt16(data, offset); offset += 2;
                int rrMs = Mathf.RoundToInt(rr * 1000f / 1024f);
                if (rrMs > 0) pkt.RRIntervalsMs.Add(rrMs);
            }
        }
        return pkt;
    }

    // ── ECG ────────────────────────────────────────────────────────────

    public struct EcgPacket
    {
        public DateTime Timestamp;
        public long DeviceTimestampNs;
        public List<int> SamplesMicrovolts;
    }

    /// <summary>
    /// Decodes a Polar PMD ECG frame.
    /// Layout: byte[0]=0x00 (ECG type), bytes[1-8]=device timestamp (ns, LE int64),
    /// byte[9]=frameType (0x00), bytes[10+]=73 x 3-byte signed 24-bit LE microvolts.
    /// </summary>
    public static EcgPacket DecodeEcg(byte[] data)
    {
        var pkt = new EcgPacket { Timestamp = DateTime.Now, SamplesMicrovolts = new List<int>() };
        if (data == null || data.Length < 11 || data[0] != 0x00) return pkt;

        pkt.DeviceTimestampNs = BitConverter.ToInt64(data, 1);
        for (int i = 10; i + 2 < data.Length; i += 3)
        {
            int val = data[i] | (data[i + 1] << 8) | (data[i + 2] << 16);
            if ((val & 0x800000) != 0) val |= unchecked((int)0xFF000000); // sign extend 24-bit
            pkt.SamplesMicrovolts.Add(val);
        }
        return pkt;
    }

    // ── ACC ────────────────────────────────────────────────────────────

    public struct AccPacket
    {
        public DateTime Timestamp;
        public long DeviceTimestampNs;
        public List<Vector3Int> SamplesMilliG;
    }

    public struct Vector3Int
    {
        public short X, Y, Z;
        public Vector3Int(short x, short y, short z) { X = x; Y = y; Z = z; }
    }

    /// <summary>
    /// Decodes a Polar PMD ACC frame.
    /// Layout: byte[0]=0x02 (ACC type), bytes[1-8]=device timestamp (ns, LE int64),
    /// byte[9]=frameType (must be 0x01 for 16-bit resolution),
    /// bytes[10+]=N x 6-byte tuples of (int16 X, int16 Y, int16 Z) in milli-G.
    /// </summary>
    public static AccPacket DecodeAcc(byte[] data)
    {
        var pkt = new AccPacket { Timestamp = DateTime.Now, SamplesMilliG = new List<Vector3Int>() };
        if (data == null || data.Length < 11 || data[0] != 0x02) return pkt;

        pkt.DeviceTimestampNs = BitConverter.ToInt64(data, 1);
        if (data[9] != 0x01) return pkt; // only 16-bit frame type supported

        for (int i = 10; i + 5 < data.Length; i += 6)
        {
            short x = BitConverter.ToInt16(data, i);
            short y = BitConverter.ToInt16(data, i + 2);
            short z = BitConverter.ToInt16(data, i + 4);
            pkt.SamplesMilliG.Add(new Vector3Int(x, y, z));
        }
        return pkt;
    }

    // ── HRV ────────────────────────────────────────────────────────────

    /// <summary>
    /// Computes RMSSD (root mean square of successive differences) from a list
    /// of RR intervals in milliseconds. Requires at least 2 intervals.
    /// </summary>
    public static double ComputeRMSSD(List<int> rr)
    {
        if (rr == null || rr.Count < 2) return 0;
        double sumSq = 0; int count = 0;
        for (int i = 1; i < rr.Count; i++) { double d = rr[i] - rr[i - 1]; sumSq += d * d; count++; }
        return count > 0 ? Math.Sqrt(sumSq / count) : 0;
    }

    /// <summary>
    /// IQR-based outlier filter for RR intervals. Removes values outside
    /// [Q1 - mult*IQR, Q3 + mult*IQR]. Default multiplier is 1.5.
    /// </summary>
    public static List<int> FilterRROutliers(List<int> rr, double mult = 1.5)
    {
        if (rr.Count < 4) return new List<int>(rr);
        var s = rr.OrderBy(x => x).ToList();
        double q1 = s[(int)(s.Count * 0.25)], q3 = s[(int)(s.Count * 0.75)], iqr = q3 - q1;
        double lo = q1 - mult * iqr, hi = q3 + mult * iqr;
        return rr.Where(x => x >= lo && x <= hi).ToList();
    }
}
