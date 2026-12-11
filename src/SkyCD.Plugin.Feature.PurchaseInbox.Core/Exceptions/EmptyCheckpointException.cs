using System.IO;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Exceptions;

public sealed class EmptyCheckpointException()
    : IOException("The scan checkpoint is empty.");
