namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Exceptions;

public sealed class InspectionLimitException() : Exception("The message exceeds the configured safe inspection limits.");
