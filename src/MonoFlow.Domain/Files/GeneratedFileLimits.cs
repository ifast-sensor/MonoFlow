namespace MonoFlow.Domain;
// The ceiling for a file the system draws itself, whichever lane produced it. It is a carrier budget rather
// than a content budget: a Skia PDF embeds two whole font faces (~9 MB) before one page of content, so the
// same number has to serve artifacts and document carriers alike. Uploaded originals use FileUploadLimits
// and the template ceilings, which are a different question about a different file.
public static class GeneratedFileLimits
{
    public const int MaximumBytes=20*1024*1024;
}
