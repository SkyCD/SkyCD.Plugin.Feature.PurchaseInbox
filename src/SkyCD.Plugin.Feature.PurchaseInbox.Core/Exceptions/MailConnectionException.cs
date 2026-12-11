namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Exceptions;

public enum ConnectionFailure { Authentication, Certificate, Connectivity }

public sealed class MailConnectionException(ConnectionFailure failure, Exception? innerException)
    : Exception(failure switch
    {
        ConnectionFailure.Authentication => "IMAP authentication failed. Check the username and app password; OAuth-only providers require separate integration.",
        ConnectionFailure.Certificate => "IMAP TLS validation failed. Check the server hostname and certificate trust.",
        _ => "IMAP connection failed. Check the hostname, port and network, then reconnect."
    }, innerException)
{
    public MailConnectionException(ConnectionFailure failure) : this(failure, null)
    {
    }

    public ConnectionFailure Failure { get; } = failure;
}
