using System.IO;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Exceptions;

public sealed class UnexpectedPdfWorkerOutputException()
    : IOException("The PDF worker returned unexpected trailing output.");
