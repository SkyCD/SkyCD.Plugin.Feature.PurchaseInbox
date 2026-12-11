using System.IO;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Exceptions;

public sealed class InvalidPdfWorkerStatusException()
    : IOException("The PDF worker result status or payload is invalid.");
