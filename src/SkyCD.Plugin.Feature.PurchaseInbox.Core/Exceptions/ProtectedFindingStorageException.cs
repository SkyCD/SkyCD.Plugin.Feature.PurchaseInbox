namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Exceptions;

public sealed class ProtectedFindingStorageException(Exception innerException)
    : IOException("Protected finding storage failed.", innerException);
