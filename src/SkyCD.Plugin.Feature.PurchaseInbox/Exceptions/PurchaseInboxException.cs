namespace SkyCD.Plugin.Feature.PurchaseInbox.Exceptions;

public sealed class PurchaseInboxException : Exception
{
    public PurchaseInboxException() : base("Purchase Inbox could not complete this operation. Check the open writable catalog, protected storage, account credentials, TLS settings and destination permissions.") { }
}
