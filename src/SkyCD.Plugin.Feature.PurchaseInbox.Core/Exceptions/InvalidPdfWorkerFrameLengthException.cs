using System.IO;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Exceptions;

public sealed class InvalidPdfWorkerFrameLengthException()
    : IOException("The PDF worker frame length is outside the allowed range.");
