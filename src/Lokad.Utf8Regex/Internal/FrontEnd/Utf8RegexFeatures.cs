namespace Lokad.Utf8Regex.Internal.FrontEnd;

internal readonly record struct Utf8RegexFeatures(
    bool HasAbsoluteStartAnchor, bool HasCaptureNodes, bool HasUnboundedRepeat = false);
