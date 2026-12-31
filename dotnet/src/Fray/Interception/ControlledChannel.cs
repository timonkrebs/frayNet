using System.Threading.Channels;

namespace Fray.Interception;

/// <summary>
/// Replacements for the members of <see cref="Channel"/>, used by the IL rewriter. No
/// others are necessary, because the readers and writers of these channels know Fray.
/// </summary>
[Replaces(typeof(Channel))]
public static class ControlledChannel
{
    public static Channel<T> CreateUnbounded<T>() => new ModelledChannel<T>(Channel.CreateUnbounded<T>());

    public static Channel<T> CreateUnbounded<T>(UnboundedChannelOptions options) =>
        new ModelledChannel<T>(Channel.CreateUnbounded<T>(options), hasSingleReader: options.SingleReader,
            allowsSynchronousContinuations: options.AllowSynchronousContinuations);

    public static Channel<T> CreateBounded<T>(int capacity) =>
        new ModelledChannel<T>(Channel.CreateBounded<T>(capacity), capacity);

    public static Channel<T> CreateBounded<T>(BoundedChannelOptions options) => CreateBounded<T>(options, null);

    public static Channel<T> CreateBounded<T>(BoundedChannelOptions options, Action<T>? itemDropped) =>
        new ModelledChannel<T>(Channel.CreateBounded<T>(options,
                itemDropped == null ? null : item => LibraryCode.Call(itemDropped, item)), options.Capacity,
            dropsItems: options.FullMode != BoundedChannelFullMode.Wait,
            allowsSynchronousContinuations: options.AllowSynchronousContinuations);

#if NET9_0_OR_GREATER
    public static Channel<T> CreateUnboundedPrioritized<T>() =>
        new ModelledChannel<T>(Channel.CreateUnboundedPrioritized<T>());

    public static Channel<T> CreateUnboundedPrioritized<T>(UnboundedPrioritizedChannelOptions<T> options) =>
        new ModelledChannel<T>(Channel.CreateUnboundedPrioritized(options),
            allowsSynchronousContinuations: options.AllowSynchronousContinuations);
#endif
}
