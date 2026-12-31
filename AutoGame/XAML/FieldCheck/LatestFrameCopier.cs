using OpenCvSharp;

namespace AutoGameApprication.Automation;

// アプリの CaptureService.cs にあるものと同じ形（あちらを読むと、ほかの多くのファイルも要るため）。
public delegate bool LatestFrameCopier(ref long lastFrameNumber, out Mat? frame);
