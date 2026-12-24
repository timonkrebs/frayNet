namespace Fray.TargetCode;

/// <summary>
/// Plain code that gets tasks and tokens from somewhere. It is never run: the tests look
/// at which of them the rewriter passes on to Fray right away.
/// </summary>
public static class ReturnedTaskTargets
{
    public interface ISource
    {
        ValueTask<int> GetAsync();

        Task Current { get; }
    }

    public abstract class Source
    {
        public Task? Last { get; set; }

        public CancellationToken Token { get; set; }

        public abstract Task GetAsync();

        public Task GetLastAsync() => Last!;
    }

    /// <summary>Something else may have started them just now. Every method has one call of this kind.</summary>
    public static class New
    {
        public static Task OfALibrary(Stream stream) => stream.FlushAsync();

        public static Task<string?> WithAResult(TextReader reader) => reader.ReadLineAsync();

        public static ValueTask Values(Stream stream) => stream.WriteAsync(ReadOnlyMemory<byte>.Empty);

        public static ValueTask<int> ValuesWithAResult(Stream stream) => stream.ReadAsync(Memory<byte>.Empty);

        public static ValueTask<T> OfAnUnknownType<T>(IAsyncEnumerable<T> items, Func<IAsyncEnumerable<T>, ValueTask<T>> find) =>
            find(items);

        public static Task OfADelegate(Func<Task> start) => start();

        public static Task<List<T[]>> OfADelegateWithAResult<T>(Func<int, Task<List<T[]>>> start) => start(1);

        /// <summary>Such as one that a mocking library implements.</summary>
        public static ValueTask<int> OfAnInterface(ISource source) => source.GetAsync();

        public static Task OfAnOverride(Source source) => source.GetAsync();

        public static void Forgotten(Stream stream) => stream.FlushAsync();

        public static CancellationToken Token(ParallelOptions options) => options.CancellationToken;

        public static bool TokenOfTheCaller(string text, CancellationToken token) => text == "" && token.CanBeCanceled;

        public static CancellationTokenSource TokenSource(Func<CancellationTokenSource> start) => start();
    }

    /// <summary>Fray knows them already, or they can be older.</summary>
    public static class Known
    {
        public static Task OfTheSameProject(Source source) => source.GetLastAsync();

        public static Task OfAProperty(Source source) => source.Last!;

        public static Task OfAPropertyOfAnInterface(ISource source) => source.Current;

        public static Task<int> OfACollection(List<Task<int>> tasks) => tasks.Find(_ => true) ?? tasks[0];

        public static Task[] Several(List<Task> tasks) => tasks.ToArray();

        public static Task<int> Completed(bool isCanceled) =>
            isCanceled ? Task.FromCanceled<int>(new CancellationToken(true)) : Task.FromResult(1);

        public static Task Controlled() => Task.WhenAny(Task.Run(() => { }), Task.Delay(1));

        public static Task<T> OfAFactory<T>(Lazy<Task<T>> lazy) => lazy.Value;

        public static CancellationToken Token(Source source) => source.Token;

        public static CancellationToken OwnToken() => new CancellationTokenSource(100).Token;
    }
}
