using System.IO;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Exceptions;

public sealed class UnsupportedCheckpointVersionException(int version)
    : IOException($"The scan checkpoint version {version} is unsupported.");
