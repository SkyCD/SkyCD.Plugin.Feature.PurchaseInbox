using System.IO;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Exceptions;

public sealed class InvalidPdfWorkerHandshakeException()
    : IOException("The PDF worker handshake is invalid.");
