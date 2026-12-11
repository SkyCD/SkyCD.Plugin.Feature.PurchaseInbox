using System.IO;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Exceptions;

public sealed class InvalidPdfWorkerTextException()
    : IOException("The PDF worker returned invalid text.");
