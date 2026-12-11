using System.IO;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Exceptions;

public sealed class PdfWorkerDiagnosticsLimitException()
    : IOException("The PDF worker diagnostics exceeded the allowed size.");
