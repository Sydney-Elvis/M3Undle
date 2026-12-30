namespace M3Undle.Core.MpegTs;

internal enum MpegTsStartupKind
{
    None = 0,
    PacketBoundary = 1,
    PatPmt = 2,
    H264Idr = 3,
}
