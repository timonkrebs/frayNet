using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>
/// Plain code that catches every exception. In an async method, the compiler does so
/// as well, to put the exception into the task.
/// </summary>
public static class CatchTargets
{
    // -----------------------------------------------------------------
    // Handlers that go on
    // -----------------------------------------------------------------

    private static bool IsKnown(Exception e) => e.Message.Length > 0;

    private static void Ignore<TException>(Action work) where TException : Exception
    {
        try
        {
            work();
        }
        catch (TException)
        {
        }
    }

    private static readonly Action<Action>[] Ignoring =
    {
        work =>
        {
            try
            {
                work();
            }
            catch
            {
            }
        },
        work =>
        {
            try
            {
                work();
            }
            catch (TimeoutException)
            {
                throw;
            }
            catch (Exception e)
            {
                Expect(IsKnown(e), "There is no message.");
            }
        },
        work =>
        {
            try
            {
                work();
            }
            catch (Exception e)
            {
                if (!IsKnown(e))
                {
                    throw;
                }
            }
        },
        work =>
        {
            try
            {
                work();
            }
            catch (Exception e) when (IsKnown(e))
            {
            }
        },
        work =>
        {
            try
            {
                try
                {
                    work();
                }
                catch (Exception e)
                {
                    throw new InvalidOperationException("It did not work.", e);
                }
            }
            catch (InvalidOperationException e)
            {
                Expect(e.InnerException != null, "There is no reason.");
            }
        },
        Ignore<Exception>,
        async work =>
        {
            try
            {
                work();
            }
            catch (Exception e)
            {
                await Task.CompletedTask;
                Expect(IsKnown(e), "There is no message.");
            }
        },
        async work =>
        {
            try
            {
                work();
            }
            catch
            {
                await Task.CompletedTask;
            }
        },
    };

    // -----------------------------------------------------------------
    // Code that forgets the tasks it gets
    // -----------------------------------------------------------------

    private static readonly Action<Action>[] Forgetting =
    {
        async work =>
        {
            work();
            await Task.CompletedTask;
        },
        work =>
        {
            async Task Work()
            {
                work();
                await Task.CompletedTask;
            }
            _ = Work();
        },
        work =>
        {
            async Task<int> Work()
            {
                work();
                return await Task.FromResult(1);
            }
            _ = Work();
        },
        work =>
        {
            async ValueTask Work()
            {
                work();
                await Task.CompletedTask;
            }
            _ = Work();
        },
        work =>
        {
            async ValueTask<int> Work()
            {
                work();
                return await Task.FromResult(1);
            }
            _ = Work();
        },
        work =>
        {
            async IAsyncEnumerable<int> Work()
            {
                work();
                yield return await Task.FromResult(1);
            }
            _ = Work().GetAsyncEnumerator().MoveNextAsync();
        },
    };

    // -----------------------------------------------------------------
    // Code that cleans up
    // -----------------------------------------------------------------

    private sealed class Resource : IAsyncDisposable
    {
        public int CleanUps { get; private set; }

        public ValueTask DisposeAsync()
        {
            CleanUps++;
            return default;
        }
    }

    private static readonly Func<Action, IAsyncDisposable, Task>[] CleaningUp =
    {
        (work, resource) =>
        {
            try
            {
                work();
            }
            finally
            {
                _ = resource.DisposeAsync();
            }
            return Task.CompletedTask;
        },
        (work, resource) =>
        {
            try
            {
                work();
            }
            catch
            {
                _ = resource.DisposeAsync();
                throw;
            }
            return Task.CompletedTask;
        },
        (work, resource) =>
        {
            try
            {
                work();
            }
            catch (Exception)
            {
                try
                {
                    _ = resource.DisposeAsync();
                }
                catch (TimeoutException)
                {
                }
                throw;
            }
            return Task.CompletedTask;
        },
        async (work, resource) =>
        {
            try
            {
                work();
            }
            finally
            {
                await resource.DisposeAsync();
            }
        },
        async (work, resource) =>
        {
            await using (resource)
            {
                work();
            }
        },
    };

    // -----------------------------------------------------------------
    // What they do
    // -----------------------------------------------------------------

    public static void EveryHandlerWorks()
    {
        static void Fail() => throw new FormatException("This is no number.");

        foreach (var run in Ignoring)
        {
            run(Fail);
        }
        foreach (var run in CleaningUp)
        {
            var resource = new Resource();
            Throws<FormatException>(() => run(Fail, resource).GetAwaiter().GetResult());
            Expect(resource.CleanUps == 1, $"It cleans up {resource.CleanUps} times.");
        }
    }

    /// <summary>Background threads that go on whatever happens, also when the caller is done.</summary>
    public static void WorkersNeverStop()
    {
        var gate = new object();
        var handled = 0;

        void Handle()
        {
            lock (gate)
            {
                handled++;
            }
        }

        foreach (var run in Ignoring.Concat(Forgetting))
        {
            new Thread(() =>
            {
                while (true)
                {
                    run(Handle);
                }
            })
            { IsBackground = true }.Start();
        }
        Handle();
    }

    /// <summary>Background threads that still need to clean up when the caller is done.</summary>
    public static void WorkersCleanUp(IAsyncDisposable resource)
    {
        using var started = new CountdownEvent(CleaningUp.Length);
        foreach (var run in CleaningUp)
        {
            new Thread(() => run(() =>
            {
                started.Signal();
                Thread.Sleep(Timeout.Infinite);
            }, resource))
            { IsBackground = true }.Start();
        }
        started.Wait();
    }

    public static void WaitsForeverWhateverHappens()
    {
        while (true)
        {
            try
            {
                new TaskCompletionSource().Task.Wait();
            }
            catch (Exception)
            {
            }
        }
    }

    public static void LoopsForeverWhateverHappens()
    {
        var gate = new object();
        while (true)
        {
            try
            {
                lock (gate)
                {
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
