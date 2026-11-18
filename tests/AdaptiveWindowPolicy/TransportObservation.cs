namespace SkadiNet
{
    // Pure-policy fixture contract. Native Steam sampling is verified separately.
    internal struct TransportObservation
    {
        internal double TimestampSeconds;
        internal float RttMs;
        internal float OutBytesPerSecond;
        internal float LocalQuality;
        internal float RemoteQuality;
        internal int PendingBytes;
        internal int UnackedBytes;
    }
}
