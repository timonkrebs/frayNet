using System.CodeDom.Compiler;
using System.Data.Common;
using System.IO.Compression;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Fray.TargetLibrary;
using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Threads that share a <see cref="StringBuilder"/>, a <see cref="Random"/>, a stream, or a reader or writer.</summary>
public static class UnsafeObjectTargets
{
    private static void Run(params Action[] actions)
    {
        var threads = Array.ConvertAll(actions, action => new Thread(new ThreadStart(action)));
        foreach (var thread in threads)
        {
            thread.Start();
        }
        foreach (var thread in threads)
        {
            thread.Join();
        }
    }

    private static T Share<T>(T value) => value;

    /// <summary>Tests do that to look at the output.</summary>
    private static void WithConsole(TextWriter writer, Action use)
    {
        var (output, errors) = (Console.Out, Console.Error);
        Console.SetOut(writer);
        Console.SetError(writer);
        try
        {
            use();
        }
        finally
        {
            Console.SetOut(output);
            Console.SetError(errors);
        }
    }

    private static void WithInput(string text, Action use)
    {
        var input = Console.In;
        Console.SetIn(new StringReader(text));
        try
        {
            use();
        }
        finally
        {
            Console.SetIn(input);
        }
    }

    /// <summary>It is fine if the other thread was faster.</summary>
    private static void UnlessClosed(Action use)
    {
        try
        {
            use();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    // -----------------------------------------------------------------
    // Simultaneous calls
    // -----------------------------------------------------------------

    /// <param name="calls">The names of both methods, and maybe how they are called.</param>
    public static void CallsAtTheSameTime(string calls)
    {
        var (first, second) = CallsOfText(calls) ?? CallsOfRandom(calls) ?? CallsOfMemoryStreams(calls) ?? CallsOfReaders(calls) ??
            CallsOfWriters(calls) ?? CallsOfOtherStreams(calls) ?? throw new ArgumentOutOfRangeException(nameof(calls), calls, null);
        Run(first, second);
    }

    private static (Action, Action)? CallsOfText(string calls)
    {
        var text = new StringBuilder("text");
        var other = new StringBuilder();
        var writer = new StringWriter(text);
        var utf8Writer = new Utf8Writer();
        var chunks = text.GetChunks();
        var number = 5;
        return calls switch
        {
            "StringBuilder.Append and StringBuilder.Append" => (() => text.Append("a"), () => text.Append('b')),
            "StringBuilder.AppendLine and StringBuilder.ToString" => (() => text.AppendLine(), () => text.ToString()),
            "StringBuilder.Insert and StringBuilder.get_Length" => (() => text.Insert(0, "a"), () => _ = text.Length),
            "StringBuilder.Append and StringBuilder.Append (in an interpolated string)" =>
                (() => text.Append($"{number}"), () => text.Append($"a{number}b")),
            "StringBuilder.Append and StringBuilder.ToString (in an interpolated string)" =>
                (() => text.Append("a"), () => _ = $"Text: {text}"),
            "StringBuilder.Append and StringBuilder.ToString (in a sum)" => (() => text.Append("a"), () => _ = "Text: " + text),
            "StringBuilder.Append and StringBuilder.Append (of the other one)" =>
                (() => text.Append("a"), () => other.Append(text)),
            "StringBuilder.Append and StringBuilder.Equals" => (() => text.Append("a"), () => text.Equals(other)),
            "StringBuilder.ToString and DbConnectionStringBuilder.AppendKeyValuePair" =>
                (() => text.ToString(), () => DbConnectionStringBuilder.AppendKeyValuePair(text, "a", "b")),
            "StringBuilder.Remove and StringBuilder.get_Chars" => (() => text.Remove(0, 2), () => _ = text[1]),
            "StringBuilder.Replace and StringBuilder.set_Chars" => (() => text.Replace("ex", "aaa"), () => text[1] = 'a'),
            "StringBuilder.EnsureCapacity and StringBuilder.set_Chars" => (() => text.EnsureCapacity(100), () => text[1] = 'a'),
            "StringBuilder.set_Length and StringBuilder.GetChunks" => (() => text.Length = 1, () => text.GetChunks()),
            "StringBuilder.set_Length and StringBuilder.GetChunks (which goes on)" => (() => text.Length = 1, () => chunks.MoveNext()),
            "StringBuilder.Clear and StringBuilder.Clear (as a delegate)" => (() => Call(text.Clear), () => Call(text.Clear)),
#if NET11_0_OR_GREATER
            "StringBuilder.MoveChunks and StringBuilder.ToString" =>
                (() => StringBuilder.MoveChunks(text), () => text.ToString()),
#endif
            "StringWriter.WriteLine and StringWriter.ToString" => (() => writer.WriteLine("a"), () => writer.ToString()),
            "StringWriter.Write and StringBuilder.ToString" => (() => writer.Write('a'), () => text.ToString()),
            "StringWriter.WriteLine and StringWriter.WriteLine (as a delegate)" =>
                (() => new List<string> { "a" }.ForEach(writer.WriteLine), () => new List<string> { "b" }.ForEach(writer.WriteLine)),
            "StringWriter.WriteLine and StringWriter.ToString (in a generic method)" =>
                (() => writer.WriteLine("a"), () => TextOf(writer)),
            "TextWriter.SyncTextWriter.WriteLine and StringWriter.ToString" =>
                (() => TextWriter.Synchronized(writer).WriteLine("a"), () => writer.ToString()),
            "TextWriter.SyncTextWriter.WriteLine and TextWriter.SyncTextWriter.WriteLine (of another one)" =>
                (() => TextWriter.Synchronized(writer).WriteLine("a"), () => TextWriter.Synchronized(writer).WriteLine("b")),
            "UnsafeObjectTargets.Utf8Writer.Write and UnsafeObjectTargets.Utf8Writer.ToString" =>
                (() => utf8Writer.Write("a"), () => utf8Writer.ToString()),
            _ => null,
        };
    }

    private static void Call(Func<StringBuilder> method) => method();

    private static string? TextOf<T>(T writer) where T : TextWriter => writer.ToString();

    /// <summary>Tests often have such a class. It does not change how the writer works.</summary>
    private sealed class Utf8Writer : StringWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
    }

    private static (Action, Action)? CallsOfRandom(string calls)
    {
        var random = new Random(1);
        return calls switch
        {
            "Random.Next and Random.Next" => (() => random.Next(), () => random.Next(10)),
            "Random.Next and Random.Next (without a seed)" => (() => Unseeded.Next(), () => Unseeded.Next()),
            "Random.NextBytes and Random.NextDouble" => (() => random.NextBytes(new byte[2]), () => random.NextDouble()),
            "Random.Shuffle and Random.GetItems" =>
                (() => random.Shuffle(new[] { 1, 2 }), () => random.GetItems(new[] { 1, 2 }, 1)),
            _ => null,
        };
    }

    private static readonly Random Unseeded = new();

    private static (Action, Action)? CallsOfMemoryStreams(string calls)
    {
        var stream = new MemoryStream();
        stream.Write(new byte[] { 1, 2, 3, 4 });
        stream.Position = 0;
        var counting = new CountingStream();
        var buffer = new LockedBuffer();
        return calls switch
        {
            "MemoryStream.Write and MemoryStream.WriteByte" => (() => stream.Write(new byte[2], 0, 2), () => stream.WriteByte(5)),
            "MemoryStream.Write and MemoryStream.ToArray" => (() => stream.Write(new byte[2]), () => stream.ToArray()),
            "MemoryStream.WriteAsync and MemoryStream.WriteAsync" =>
                (() => stream.WriteAsync(new byte[2]).AsTask().Wait(), () => stream.WriteAsync(new byte[2], 0, 2).Wait()),
            "MemoryStream.Read and MemoryStream.ReadByte" => (() => stream.Read(new byte[2], 0, 2), () => stream.ReadByte()),
            "MemoryStream.ReadExactly and MemoryStream.set_Position" =>
                (() => stream.ReadExactly(new byte[2]), () => stream.Position = 1),
            "MemoryStream.Seek and MemoryStream.CopyTo" =>
                (() => stream.Seek(1, SeekOrigin.Current), () => stream.CopyTo(new MemoryStream())),
            "MemoryStream.SetLength and MemoryStream.Read" => (() => stream.SetLength(0), () => stream.Read(new byte[2])),
            "MemoryStream.set_Capacity and MemoryStream.Write" => (() => stream.Capacity = 100, () => stream.Write(new byte[2])),
            "MemoryStream.Write and MemoryStream.Dispose" => (() => UnlessClosed(() => stream.Write(new byte[2])), stream.Dispose),
            "MemoryStream.Write and MemoryStream.Close" => (() => UnlessClosed(() => stream.Write(new byte[2])), stream.Close),
            "MemoryStream.Write and Stream.CopyTo" =>
                (() => stream.Write(new byte[2]), () => new MemoryStream(new byte[2]).CopyTo(stream)),
            "MemoryStream.Write and MemoryStream.WriteTo" =>
                (() => stream.Write(new byte[2]), () => new MemoryStream(new byte[2]).WriteTo(stream)),
            "MemoryStream.Write and JsonSerializer.Serialize" =>
                (() => stream.Write(new byte[2]), () => JsonSerializer.Serialize(stream, 5)),
            "MemoryStream.ReadByte and SHA256.HashData" => (() => stream.ReadByte(), () => SHA256.HashData(stream)),
            "MemoryStream.Write and XElement.Save" =>
                (() => stream.Write(new byte[2]), () => new XElement("a").Save(stream)),
            "UnsafeObjectTargets.CountingStream.Write and UnsafeObjectTargets.CountingStream.ToArray" =>
                (() => counting.Write(new byte[2], 0, 2), () => counting.ToArray()),
            "LockedBuffer.SetLength and LockedBuffer.Read" => (() => buffer.SetLength(2), () => _ = buffer.Read(new byte[2])),
            _ => null,
        };
    }

    /// <summary>Its own method leaves the work to the one of .NET.</summary>
    private sealed class CountingStream : MemoryStream
    {
        public int Count { get; private set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Count++;
            base.Write(buffer, offset, count);
        }
    }

    private static (Action, Action)? CallsOfReaders(string calls)
    {
        var data = Encoding.ASCII.GetBytes("1234\n5678\n9012\n");
        var stream = new MemoryStream(data);
        var reader = new StreamReader(stream);
        var text = new StringReader("1\n2\n3\n");
        var binary = new BinaryReader(stream);
        return calls switch
        {
            "StreamReader.ReadLine and StreamReader.ReadLine" => (() => reader.ReadLine(), () => reader.ReadLine()),
            "StreamReader.Peek and StreamReader.get_EndOfStream" => (() => reader.Peek(), () => _ = reader.EndOfStream),
            "StreamReader.ReadLine and MemoryStream.ReadByte" => (() => reader.ReadLine(), () => stream.ReadByte()),
            // The reader has something in its buffer by then.
            "StreamReader.ReadToEnd and MemoryStream.set_Position" when reader.Peek() >= 0 =>
                (() => reader.ReadToEnd(), () => stream.Position = 0),
            "StreamReader.Dispose and MemoryStream.Write" =>
                (reader.Dispose, () => UnlessClosed(() => stream.Write(new byte[2]))),
            "StreamReader.ReadLineAsync and StreamReader.ReadToEndAsync" =>
                (() => reader.ReadLineAsync().Wait(), () => reader.ReadToEndAsync().Wait()),
            "StringReader.ReadLine and StringReader.ReadToEnd" => (() => text.ReadLine(), () => text.ReadToEnd()),
            "BinaryReader.ReadInt32 and BinaryReader.ReadChar" => (() => binary.ReadInt32(), () => binary.ReadChar()),
            "BinaryReader.PeekChar and MemoryStream.ReadByte" => (() => binary.PeekChar(), () => stream.ReadByte()),
            _ => null,
        };
    }

    private static (Action, Action)? CallsOfWriters(string calls)
    {
        var stream = new MemoryStream();
        var writer = new StreamWriter(stream);
        var flushing = new StreamWriter(stream) { AutoFlush = true };
        var binary = new BinaryWriter(stream);
        var text = new StringWriter();
        var indented = new IndentedTextWriter(text);
        return calls switch
        {
            "StreamWriter.Write and StreamWriter.WriteLine" => (() => writer.Write("a"), () => writer.WriteLine("b")),
            "StreamWriter.Write and StreamWriter.Flush" => (() => writer.Write("a"), writer.Flush),
            "StreamWriter.WriteAsync and StreamWriter.Dispose" =>
                (() => UnlessClosed(() => writer.WriteAsync("a").Wait()), writer.Dispose),
            "StreamWriter.Write and StreamWriter.Dispose (at the end of a block)" => (() => UnlessClosed(() => writer.Write("a")), () =>
            {
                using (writer)
                {
                }
            }),
            "StreamWriter.WriteLine and MemoryStream.ToArray" => (() => flushing.WriteLine("a"), () => stream.ToArray()),
            "StreamWriter.Flush and MemoryStream.ToArray" => (() =>
            {
                writer.Write("a");
                writer.Flush();
            }, () => stream.ToArray()),
            "BinaryWriter.Write and BinaryWriter.Write" => (() => binary.Write(1), () => binary.Write("a")),
            "BinaryWriter.Seek and MemoryStream.Write" => (() => binary.Seek(0, SeekOrigin.Begin), () => stream.Write(new byte[2])),
            "IndentedTextWriter.Write and IndentedTextWriter.WriteLine" => (() => indented.Write("a"), () => indented.WriteLine("b")),
            "IndentedTextWriter.Write and StringWriter.Write" => (() => indented.Write("a"), () => text.Write("b")),
            _ => null,
        };
    }

    private static (Action, Action)? CallsOfOtherStreams(string calls)
    {
        var buffered = new BufferedStream(new MemoryStream());
        buffered.WriteByte(1);
        var deflate = new DeflateStream(new MemoryStream(), CompressionMode.Compress);
        var crypto = new CryptoStream(new MemoryStream(), new ToBase64Transform(), CryptoStreamMode.Write);
        switch (calls)
        {
            case "BufferedStream.Write and BufferedStream.WriteAsync":
                return (() => buffered.Write(new byte[2]), () => buffered.WriteAsync(new byte[2]).AsTask().Wait());
            case "BufferedStream.get_Length and BufferedStream.get_Position":
                return (() => _ = buffered.Length, () => _ = buffered.Position);
            case "DeflateStream.Write and DeflateStream.WriteAsync":
                return (() => deflate.Write(new byte[2]), () => deflate.WriteAsync(new byte[2]).AsTask().Wait());
            case "CryptoStream.Write and CryptoStream.FlushFinalBlock":
                return (() => crypto.Write(new byte[2]), crypto.FlushFinalBlock);
            case "AnonymousPipeServerStream.Write and AnonymousPipeServerStream.WriteByte":
                var pipe = new AnonymousPipeServerStream(PipeDirection.Out);
                return (() => pipe.Write(new byte[2]), () => pipe.WriteByte(1));
            default:
                if (!calls.Contains("FileStream."))
                {
                    return null;
                }
                var file = OpenFile();
                return calls switch
                {
                    "FileStream.Write and FileStream.Write" => (() => file.Write(new byte[2]), () => file.Write(new byte[2])),
                    "FileStream.Write and FileStream.Flush" => (() => file.Write(new byte[2]), file.Flush),
                    "FileStream.Write and FileStream.get_Length" => (() => file.Write(new byte[2]), () => _ = file.Length),
                    "FileStream.ReadByte and FileStream.get_Position" => (() => file.ReadByte(), () => _ = file.Position),
                    "FileStream.Write and FileStream.Close" => (() => UnlessClosed(() => file.Write(new byte[2])), file.Close),
                    "FileStream.ReadByte and FileStream.CopyTo" => (() => file.ReadByte(), () => file.CopyTo(Stream.Null)),
                    "BinaryWriter.get_BaseStream and FileStream.Write" =>
                        (() => _ = new BinaryWriter(file).BaseStream, () => file.Write(new byte[2])),
                    _ => null,
                };
        }
    }

    private static FileStream OpenFile() =>
        new(Path.GetTempFileName(), FileMode.Open, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);

    // -----------------------------------------------------------------
    // Reports
    // -----------------------------------------------------------------

    public static void ForgetsTheLock()
    {
        var log = new StringBuilder();
        var writer = new Thread(() => Write(log)) { Name = "writer" };
        writer.Start();
        Read(log);
        writer.Join();
    }

    private static void Write(StringBuilder log)
    {
        lock (log)
        {
            log.AppendLine("started");
        }
    }

    private static void Read(StringBuilder log)
    {
        if (log.ToString().Contains("error"))
        {
            throw new InvalidOperationException("There was an error.");
        }
    }

    // -----------------------------------------------------------------
    // Sharing that works
    // -----------------------------------------------------------------

    public static void SharesAnObject(string how)
    {
        var text = new StringBuilder("abcd");
        var stream = new MemoryStream();
        stream.Write(new byte[] { 1, 2, 3, 4 });
        switch (how)
        {
            case "with a lock":
                Action append = () =>
                {
                    for (var i = 0; i < 2; i++)
                    {
                        lock (text)
                        {
                            text.Append(text.Length);
                        }
                    }
                };
                Run(append, append);
                Expect(text.ToString() == "abcd4567", $"{text}");
                break;
            case "one after the other":
                using (var isAppended = new ManualResetEventSlim())
                {
                    Run(() =>
                    {
                        text.Append('e');
                        isAppended.Set();
                    }, () =>
                    {
                        isAppended.Wait();
                        text.Append('f');
                    });
                }
                Expect(text.ToString() == "abcdef", $"{text}");
                break;
            case "Random.Shared":
                Run(() => Random.Shared.Next(), () => Random.Shared.NextBytes(new byte[2]));
                break;
            case "readers of a text":
                Run(() => Expect(text.ToString() == "abcd" && text.Length == 4, "text"), () =>
                {
                    Expect($"{text}" == "abcd" && text[0] == 'a', "text");
                    foreach (var chunk in text.GetChunks())
                    {
                        Expect(chunk.Length == 4, "text");
                    }
                });
                break;
            case "different characters":
                Run(() => text[0] = 'x', () => text[1] = 'y');
                Expect(text.ToString() == "xycd", $"{text}");
                break;
            case "readers of a stream":
                Run(() => Expect(stream.ToArray().Length == 4, "length"), () => stream.WriteTo(Stream.Null));
                break;
            case "the stream of a reader that has read ahead":
                stream.Position = 0;
                var reader = new StreamReader(stream);
                Expect(reader.Peek() == 1, "text");
                Run(() => Expect(reader.Read() == 1, "text"), () => Expect(stream.ReadByte() == -1, "data"));
                break;
            case "the length of a stream while another one writes":
                Run(() => stream.Write(new byte[4]), () => Expect(stream.Length is 4 or 8 && stream.Position is 4 or 8, "length"));
                break;
            case "streams and writers that ignore Flush":
                Run(() => stream.Write(new byte[4]), stream.Flush);
                var crypto = new CryptoStream(stream, new ToBase64Transform(), CryptoStreamMode.Write);
                Run(() => crypto.Write(new byte[4]), crypto.Flush);
                var indented = new IndentedTextWriter(new StringWriter(text));
                Run(() => indented.Write("e"), indented.Flush);
                Expect(text.ToString() == "abcde", $"{text}");
                break;
            case "the next character of a reader":
                var line = new StringReader("ab");
                Run(() => Expect(line.Peek() is 'a' or 'b', "text"), () => Expect(line.Read() == 'a', "text"));
                break;
            case "async methods of a file":
                using (var file = OpenFile())
                {
                    Run(() => file.WriteAsync(new byte[] { 1, 2 }).AsTask().Wait(), () => file.WriteAsync(new byte[] { 3 }).AsTask().Wait());
                    Expect(file.Length == 3, $"{file.Length}");
                    file.Position = 0;
                    file.ReadByte(); // The others are in its buffer from now on.
                    Action read = () => Expect(file.ReadAsync(new byte[1]).AsTask().Result == 1, "data");
                    Run(read, read);
                }
                break;
            case "the length of a file that nobody writes to":
                using (var file = File.OpenRead(typeof(UnsafeObjectTargets).Assembly.Location))
                {
                    Action read = () => Expect(file.Length > 100, "length");
                    Run(() => file.ReadByte(), read);
                    Run(() => file.Seek(5, SeekOrigin.Begin), read);
                }
                break;
            case "a pipe with a reader and a writer":
                using (var server = new AnonymousPipeServerStream(PipeDirection.In))
                using (var client = new AnonymousPipeClientStream(PipeDirection.Out, server.ClientSafePipeHandle))
                {
                    client.WriteByte(1);
                    Run(() => client.WriteByte(2), () => Expect(server.ReadByte() == 1, "data"));
                }
                break;
            case "a connection with a reader and a writer":
                var name = $"fray-{Guid.NewGuid():N}"[..16];
                // Without a buffer, Windows waits until somebody reads.
                using (var server = new NamedPipeServerStream(name, PipeDirection.InOut, maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte, PipeOptions.None, inBufferSize: 64, outBufferSize: 64))
                using (var client = new NamedPipeClientStream(".", name, PipeDirection.InOut))
                {
                    client.Connect();
                    server.WaitForConnection();
                    client.WriteByte(1);
                    Run(() => server.WriteByte(2), () => Expect(server.ReadByte() == 1, "data"));
                    Expect(client.ReadByte() == 2, "data");
                }
                break;
            case "synchronized writers":
                var log = new StringWriter(text);
                var synchronized = TextWriter.Synchronized(log);
                Run(() => synchronized.Write('x'), () => synchronized.Write('x'));
                Expect(log.ToString() == "abcdxx", $"{log}");
                break;
            case "synchronized streams":
                var wrapper = Stream.Synchronized(stream);
                Run(() => wrapper.WriteByte(5), () => Stream.Synchronized(stream).WriteByte(5));
                Expect(stream.ToArray().SequenceEqual(new byte[] { 1, 2, 3, 4, 5, 5 }), "data");
                break;
            case "several calls with the lock of a synchronized writer":
                log = new StringWriter();
                synchronized = TextWriter.Synchronized(log);
                Run(() =>
                {
                    lock (synchronized)
                    {
                        synchronized.Write('x');
                        synchronized.Write('y');
                    }
                }, () => synchronized.Write('z'));
                Expect(log.ToString() is "xyz" or "zxy", $"{log}");
                break;
            case "a stream with the lock of a synchronized one":
                wrapper = Stream.Synchronized(stream);
                Run(() =>
                {
                    lock (stream)
                    {
                        stream.WriteByte(5);
                        stream.WriteByte(6);
                    }
                }, () => wrapper.WriteByte(7));
                Expect(stream.ToArray()[4..] is [5, 6, 7] or [7, 5, 6], "data");
                break;
            case "a synchronized writer of the test":
                var counter = new CharacterCounter();
                var synchronizedCounter = TextWriter.Synchronized(counter);
                Run(() => synchronizedCounter.Write('x'), () => synchronizedCounter.Write("xx"));
                Expect(counter.Count == 3, $"{counter.Count}");
                break;
            case "a synchronized writer of the test that uses another one":
                var last = new CharacterCounter();
                var first = new CharacterCounter(TextWriter.Synchronized(last));
                var synchronizedFirst = TextWriter.Synchronized(first);
                Run(() => synchronizedFirst.Write('x'), () => synchronizedFirst.Write('x'));
                Expect((first.Count, last.Count) == (2, 2), $"{first.Count}, {last.Count}");
                break;
            case "a synchronized writer of the test with a lock of its own":
                var messages = new Messages();
                var synchronizedMessages = TextWriter.Synchronized(messages);
                Run(() => synchronizedMessages.WriteLine("a"), () => synchronizedMessages.WriteLine("b"),
                    () => Expect(messages.All.Length <= 2, "messages"));
                Expect(messages.All.Length == 2, $"{messages.All.Length}");
                break;
            case "a synchronized reader of the test":
                var numbers = TextReader.Synchronized(new Numbers());
                var sum = 0;
                Run(() => Interlocked.Add(ref sum, numbers.Read()), () => Interlocked.Add(ref sum, numbers.Read()));
                Expect(sum == 1 + 2, $"{sum}");
                break;
            case "a synchronized stream of the test":
                var counted = new CountingStream();
                WriteTwice(Stream.Synchronized(counted));
                Expect(counted.Count == 2, $"{counted.Count}");
                break;
            case "a synchronized stream with a lock of its own":
                var locked = new LockedStream();
                WriteTwice(Stream.Synchronized(locked));
                Expect(locked.Length == 3, $"{locked.Length}");
                break;
            case "the console with a writer of the test":
                counter = new CharacterCounter();
                WithConsole(counter, () =>
                {
                    Run(() => Console.Write('x'), () => Console.Write('x'));
                    Run(() => Console.Error.Write('x'), () => Console.Error.Write('x'));
                });
                // Other tests may print something meanwhile.
                Expect(counter.Count >= 4, $"{counter.Count}");
                break;
            case "the console while another thread redirects it":
                log = new StringWriter();
                WithConsole(log, () =>
                {
                    counter = new CharacterCounter(Console.Out);
                    Run(() => Console.SetOut(counter), () => Console.Write('x'), () => Console.Write('x'));
                });
                Expect(log.ToString().Count(c => c == 'x') >= 2, $"{log}");
                break;
            case "several calls with the lock of the console":
                log = new StringWriter();
                WithConsole(log, () => Run(() =>
                {
                    lock (Console.Out)
                    {
                        Console.Write("x");
                        Console.Write("y");
                    }
                }, () => Console.Write("z")));
                Expect(log.ToString().Contains("xy") && log.ToString().Contains('z'), $"{log}");
                break;
            case "the input of the console":
                sum = 0;
                WithInput("1\n2\n", () =>
                {
                    Action add = () => Interlocked.Add(ref sum, int.Parse(Console.ReadLine()!));
                    Run(add, add);
                });
                Expect(sum == 1 + 2, $"{sum}");
                break;
            case "null objects":
                Run(() =>
                {
                    Stream.Null.Write(new byte[2]);
                    TextWriter.Null.Write("a");
                    BinaryWriter.Null.Write(1);
                }, () =>
                {
                    Stream.Null.Write(new byte[2]);
                    TextWriter.Null.Write("b");
                    BinaryWriter.Null.Write(2);
                    Expect(TextReader.Null.ReadLine() == null, "text");
                });
                break;
            case "a stream that others have closed already":
                using (var isClosed = new ManualResetEventSlim())
                {
                    Run(() =>
                    {
                        stream.Close();
                        isClosed.Set();
                    }, () =>
                    {
                        isClosed.Wait();
                        UnlessClosed(() => stream.ReadByte());
                    });
                }
                break;
            case "readers and writers that leave the stream open":
                Action write = () =>
                {
                    using var writer = new StreamWriter(stream, leaveOpen: true);
                    lock (stream)
                    {
                        writer.Write("a");
                        writer.Flush();
                    }
                };
                Run(write, write);
                Expect(stream.Length == 6, $"{stream.Length}");
                Run(() => stream.WriteByte(1), () => new BinaryReader(stream, Encoding.UTF8, leaveOpen: true).Dispose(),
                    () => new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true).Dispose(),
                    () => new StreamReader(stream, leaveOpen: true).Dispose());
                break;
            case "a class with a lock":
                locked = new LockedStream();
                Run(() => locked.Write(new byte[2], 0, 2), () => locked.Write(new byte[2], 0, 2));
                Expect(locked.Length == 4, $"{locked.Length}");
                break;
            case "a writer with a lock":
                var lockedWriter = new LockedWriter();
                Run(() => lockedWriter.Write("a"), () => lockedWriter.Write("b"));
                Expect(lockedWriter.ToString().Length == 2, $"{lockedWriter}");
                break;
            case "a class of a library with a lock":
                var buffer = new LockedBuffer();
                Run(() => buffer.Write(new byte[2], 0, 2), () => buffer.Write(new byte[2], 0, 2));
                Expect(buffer.Length == 4, $"{buffer.Length}");
                break;
            case "a class with a lock behind two writers":
                locked = new LockedStream();
                Action print = () => new StreamWriter(locked) { AutoFlush = true }.Write("a");
                Run(print, print);
                Expect(locked.Length == 2, $"{locked.Length}");
                break;
            case "a Random with a lock":
                var random = new LockedRandom();
                Run(() => random.Next(), () => random.NextDouble(), () => random.Shuffle(new[] { 1, 2, 3 }));
                break;
            case "a class of its own":
                var own = new Counter();
                Run(() => own.Write(new byte[2], 0, 2), () => own.WriteByte(1));
                Expect(own.Length == 3, $"{own.Length}");
                break;
            case "one per thread":
                Action fill = () =>
                {
                    var own = Share(new StringBuilder());
                    own.Append(1).Append(2);
                    Expect(own.ToString() == "12", $"{own}");
                };
                Run(fill, fill);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(how), how, null);
        }
    }

    /// <summary>The constructor of the writer asks for the position. .NET takes the lock for that as well.</summary>
    private static void WriteTwice(Stream stream) => Run(() => stream.Write(new byte[2], 0, 2), () =>
    {
        using var writer = new StreamWriter(stream, leaveOpen: true);
        writer.Write("a");
    });

    /// <summary>It would count wrong if two threads used it at the same time.</summary>
    private sealed class CharacterCounter : TextWriter
    {
        private readonly TextWriter _next;

        public CharacterCounter(TextWriter? next = null) => _next = next ?? Null;

        public int Count { get; private set; }

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            _next.Write(value);
            Count++;
        }
    }

    /// <summary>Others can look at the messages while it gets new ones.</summary>
    private sealed class Messages : TextWriter
    {
        private readonly List<string?> _messages = new();

        public string?[] All
        {
            get
            {
                lock (_messages)
                {
                    return _messages.ToArray();
                }
            }
        }

        public override Encoding Encoding => Encoding.UTF8;

        public override void WriteLine(string? value)
        {
            lock (_messages)
            {
                _messages.Add(value);
            }
        }
    }

    /// <summary>It would return a number twice if two threads used it at the same time.</summary>
    private sealed class Numbers : TextReader
    {
        private int _last;

        public override int Read() => ++_last;
    }

    private sealed class LockedStream : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (this)
            {
                base.Write(buffer, offset, count);
            }
        }
    }

    private sealed class LockedWriter : StringWriter
    {
        public override void Write(string? value)
        {
            lock (this)
            {
                base.Write(value);
            }
        }
    }

    private sealed class LockedRandom : Random
    {
        protected override double Sample()
        {
            lock (this)
            {
                return base.Sample();
            }
        }

        public override int Next()
        {
            lock (this)
            {
                return base.Next();
            }
        }
    }

    /// <summary>It only counts, but gets all calls from the methods of <see cref="Stream"/>.</summary>
    private sealed class Counter : Stream
    {
        private long _length;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => Volatile.Read(ref _length);

        public override long Position { get => Length; set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Interlocked.Add(ref _length, count);
    }

    // -----------------------------------------------------------------
    // Between two calls
    // -----------------------------------------------------------------

    /// <summary>Each call has its own lock, or does not need one. That is not enough here.</summary>
    public static void ChecksBeforeItActs(string what)
    {
        var text = new StringBuilder();
        var stream = new MemoryStream();
        Action addOnce;
        switch (what)
        {
            case "a StringBuilder with a lock for each call":
                addOnce = () =>
                {
                    bool isEmpty;
                    lock (text)
                    {
                        isEmpty = text.Length == 0;
                    }
                    if (isEmpty)
                    {
                        lock (text)
                        {
                            text.Append('a');
                        }
                    }
                };
                break;
            case "a synchronized stream":
                var wrapper = Stream.Synchronized(stream);
                addOnce = () =>
                {
                    if (wrapper.Length == 0)
                    {
                        wrapper.WriteByte(1);
                    }
                };
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(what), what, null);
        }
        Run(addOnce, addOnce);
        Expect(text.Length + stream.Length == 1, "Somebody else was faster.");
    }

    public static void PrintsWithoutALock()
    {
        var output = new StringWriter();
        WithConsole(output, () => Run(() =>
        {
            Console.Write("x");
            Console.Write("y");
        }, () => Console.Write("z")));
        Expect(output.ToString().Contains("xy"), $"{output}");
    }

    public static void ReadsTheOutputTooEarly()
    {
        var output = new StringWriter();
        WithConsole(output, () => Run(() => Console.WriteLine("a"), () => output.ToString()));
    }

    /// <summary>.NET locks a synchronized writer for each call.</summary>
    public static void WritesUnderAnotherLock()
    {
        var (writer, gate) = (TextWriter.Synchronized(new StringWriter()), new object());
        Run(() =>
        {
            lock (gate)
            {
                writer.Write("a");
            }
        }, () =>
        {
            lock (writer)
            {
                lock (gate)
                {
                }
            }
        });
    }

    // -----------------------------------------------------------------
    // Scheduling points
    // -----------------------------------------------------------------

    public static void UsesASharedObject(string how)
    {
        var text = Share(new StringBuilder("text"));
        var stream = Share(new MemoryStream());
        var writer = Share(new StringWriter(text));
        var random = Share(new Random(1));
        var number = 5;
        switch (how)
        {
            case "Append": text.Append("a"); break;
            case "Append twice": text.Append("a").Append("b"); break;
            case "interpolated string": text.Append($"{number} + {number}"); break;
            case "interpolated line": text.AppendLine($"{number}"); break;
            case "ToString": Expect(text.ToString() == "text", how); break;
            case "ToString of a text that is null": Expect(Share<StringBuilder?>(null)?.ToString() == null, how); break;
            case "text in an interpolated string": Expect($"a{text}" == "atext", how); break;
            case "text in a sum": Expect("a" + text == "atext", how); break;
            case "characters": text[0] = text[1]; break;
            case "chunks":
                foreach (var chunk in text.GetChunks())
                {
                    Expect(chunk.Length == 4, how);
                }
                break;
#if NET11_0_OR_GREATER
            case "runes":
                foreach (var rune in text.EnumerateRunes())
                {
                    Expect("text".Contains(rune.ToString()), how);
                }
                break;
#endif
            case "largest capacity": Expect(text.MaxCapacity == int.MaxValue, how); break;
            case "text in an array": Expect(new[] { text }[0].ToString() == "text", how); break;
            case "text in a list": Expect(new List<StringBuilder> { text }.Contains(text), how); break;
            case "text as an object": Expect(string.Concat("a", (object)text) == "atext" && Convert.ToString(text) == "text", how); break;
            case "text behind a reference": Expect(ToStringOf(ref text) == "text", how); break;
            case "name of a stream": Expect(stream.ToString() == "System.IO.MemoryStream", how); break;
            case "Next": random.Next(); break;
            case "Random.Shared": Random.Shared.Next(); break;
            case "Write": stream.Write(new byte[2]); break;
            case "Flush": stream.Flush(); break;
            case "properties": Expect(stream.CanRead && stream.CanSeek && !stream.CanTimeout, how); break;
            case "Position": stream.Position += 1; break;
            case "using block":
                using (stream)
                {
                    stream.WriteByte(1);
                }
                break;
            case "using block for any object":
                using (Share<IDisposable>(stream))
                {
                }
                break;
            case "wrapper":
                using (var other = Share(new StreamWriter(stream)))
                {
                    other.Write("a");
                }
                break;
            case "writer that flushes": Share(new StreamWriter(stream) { AutoFlush = true }).Write("a"); break;
            case "writer of numbers": Share(new BinaryWriter(stream)).Write(1); break;
            case "StringWriter": writer.WriteLine("a"); break;
            case "StringWriter that is null": Share<StringWriter?>(null)?.WriteLine("a"); break;
            case "encoding": Expect(writer.Encoding != null, how); break;
            case "text behind a writer": Expect(writer.GetStringBuilder() == text, how); break;
            case "synchronized writer": TextWriter.Synchronized(writer).Write("a"); break;
            case "name of a synchronized writer": Expect(TextWriter.Synchronized(writer).ToString() != "text", how); break;
            case "synchronized writer of the test": TextWriter.Synchronized(Share(new CharacterCounter())).Write('a'); break;
            case "console":
                Console.Out.Write("");
                Console.Write("");
                break;
            case "console that writes to a text": WithConsole(writer, () => Console.WriteLine("a")); break;
            case "console that reads a text": WithInput("a", () => Expect(Console.ReadLine() == "a", "input")); break;
            case "console that ignores the text": WithConsole(TextWriter.Null, () => Console.WriteLine("a")); break;
            case "argument": new MemoryStream(new byte[2]).CopyTo(stream); break;
            case "argument of the test": Expect(LengthOf(stream) == 0, how); break;
            case "delegate": new List<string> { "a", "b" }.ForEach(writer.Write); break;
            case "stream of the test": Share(new Counter()).Write(new byte[2], 0, 2); break;
            case "writer of a library": Share(new CountingWriter()).Write('a'); break;
            case "stream behind a writer": Expect(Share(new BinaryWriter(stream)).BaseStream == stream, how); break;
            default: throw new ArgumentOutOfRangeException(nameof(how), how, null);
        }
    }

    private static long LengthOf(Stream stream) => stream.Length;

    private static string ToStringOf(ref StringBuilder text) => text.ToString();

    // -----------------------------------------------------------------
    // Private objects
    // -----------------------------------------------------------------

    /// <summary>No other thread can ever know the objects.</summary>
    public static void UsesItsOwnObject(string kind)
    {
        var number = 5;
        switch (kind)
        {
            case "text":
                var text = new StringBuilder();
                text.Append("a").Append(number).AppendLine();
                text[0] = 'b';
                text.Length--;
                Expect(text.ToString().StartsWith("b5"), kind);
                break;
            case "chain":
                Expect(new StringBuilder("a").Append('b').Insert(0, "c").ToString() == "cab", kind);
                break;
            case "interpolated string":
                var result = new StringBuilder();
                result.Append($"{number} + {number}");
                Expect($"{result}" == "5 + 5" && "" + result == "5 + 5", kind);
                break;
            case "loop":
                var lines = new StringBuilder();
                for (var i = 0; i < 3; i++)
                {
                    lines.Append(i);
                }
                Expect(lines.ToString() == "012", kind);
                break;
            case "random numbers":
                var random = new Random(1);
                Expect(random.Next(10) < 10 && random.NextDouble() < 1, kind);
                break;
            case "random numbers without a seed":
                var unseeded = new Random();
                Expect(unseeded.Next(10) < 10 && Random.Shared.NextDouble() < 1, kind);
                break;
            case "stream":
                using (var stream = new MemoryStream())
                {
                    stream.WriteByte(1);
                    stream.Position = 0;
                    Expect(stream.ReadByte() == 1 && stream.ToArray().Length == 1, kind);
                }
                break;
            case "reader and writer":
                using (var stream = new MemoryStream())
                using (var writer = new StreamWriter(stream))
                {
                    writer.WriteLine("a");
                    writer.Flush();
                    stream.Position = 0;
                    using var reader = new StreamReader(stream);
                    Expect(reader.ReadLine() == "a" && reader.EndOfStream, kind);
                }
                break;
            case "file":
                using (var file = File.OpenRead(typeof(UnsafeObjectTargets).Assembly.Location))
                {
                    Expect(file.ReadByte() > 0 && file.Length > 100, kind);
                }
                break;
            case "StringWriter":
                var written = new StringWriter();
                written.Write("a");
                written.GetStringBuilder().Append('b');
                Expect(written.ToString() == "ab", kind);
                break;
            case "arguments":
                var source = new MemoryStream(new byte[] { 1, 2 });
                var target = new MemoryStream();
                source.CopyTo(target);
                JsonSerializer.Serialize(target, number);
                Expect(target.Length == 3, kind);
                break;
            case "null at first":
                StringBuilder? later = null;
                if (number > 0)
                {
                    later = new StringBuilder();
                    later.Append('a');
                }
                Expect(later?.ToString() == "a", kind);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    /// <summary>The same in a method that waits in between. The compiler turns its variables into fields.</summary>
    public static async Task UsesItsOwnObjectWhileItWaits(string kind)
    {
        switch (kind)
        {
            case "text":
                var text = new StringBuilder();
                text.Append('a');
                await Task.CompletedTask;
                text.Append($"{text.Length}");
                Expect(text.ToString() == "a1", kind);
                break;
            case "stream":
                await using (var stream = new MemoryStream())
                {
                    await using (var writer = new StreamWriter(stream, leaveOpen: true))
                    {
                        await writer.WriteAsync("ab");
                    }
                    stream.Position = 0;
                    using var reader = new StreamReader(stream);
                    Expect(await reader.ReadToEndAsync() == "ab", kind);
                }
                break;
            case "random numbers":
                var random = new Random(1);
                random.Next();
                await Task.CompletedTask;
                random.Next();
                break;
            case "random numbers without a seed":
                var unseeded = new Random();
                unseeded.Next();
                await Task.CompletedTask;
                unseeded.Next();
                break;
            case "list":
                var list = new List<int> { 1, 2 };
                var sum = 0;
                foreach (var number in list)
                {
                    await Task.CompletedTask;
                    sum += number;
                }
                Expect(sum == 3 && list.Count == 2, kind);
                break;
            case "array":
                var numbers = new int[2];
                numbers[0] = 1;
                await Task.CompletedTask;
                numbers[1] = numbers[0] + 1;
                Expect(numbers[1] == 2, kind);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    /// <summary>Others might know the object, although it is in a variable of an async method.</summary>
    public static async Task SharesAnObjectWhileItWaits(string how)
    {
        switch (how)
        {
            case "argument":
                await AppendTwice(Share(new StringBuilder()));
                break;
            case "result of a method":
                var text = Share(new StringBuilder());
                text.Append('a');
                await Task.CompletedTask;
                text.Append('b');
                break;
            case "passed on in between":
                var ownText = new StringBuilder();
                ownText.Append('a');
                await Task.CompletedTask;
                Share(ownText);
                ownText.Append('b');
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(how), how, null);
        }
    }

    private static async Task AppendTwice(StringBuilder text)
    {
        text.Append('a');
        await Task.CompletedTask;
        text.Append('b');
    }

    /// <summary>The iterators themselves need some steps as well.</summary>
    public static async Task EnumeratesObjects(string what)
    {
        await foreach (var item in what switch
        {
            "a constant" => EnumerateConstant(),
            "the content of a text" => EnumerateContent(),
            "a text" => EnumerateText(),
            _ => throw new ArgumentOutOfRangeException(nameof(what), what, null),
        })
        {
            Expect(item is "ab" or StringBuilder { Length: 2 }, what);
        }
    }

    private static async IAsyncEnumerable<object> EnumerateConstant()
    {
        await Task.CompletedTask;
        yield return "ab";
    }

    private static async IAsyncEnumerable<object> EnumerateContent()
    {
        var text = new StringBuilder();
        text.Append('a');
        await Task.CompletedTask;
        text.Append('b');
        yield return text.ToString();
    }

    private static async IAsyncEnumerable<object> EnumerateText()
    {
        var text = new StringBuilder();
        text.Append('a');
        await Task.CompletedTask;
        text.Append('b');
        yield return text;
    }

    /// <summary>
    /// Uses its own object once more after others might know it. Every lambda is a method of its own.
    /// </summary>
    public static void UsesWhatItPassedOn(string how)
    {
        Action use = how switch
        {
            "to a method" => () =>
            {
                var text = new StringBuilder();
                Share(text);
                text.Append('a');
            },
            "at the end of a chain" => () =>
            {
                var text = new StringBuilder();
                for (var i = 0; i < 2; i++)
                {
                    Share(text.Append('a'));
                }
            },
            "with an interpolated string" => () =>
            {
                var text = new StringBuilder();
                Share(text);
                text.Append($"{1}{2}");
            },
            "in another list" => () =>
            {
                var text = new StringBuilder();
                Share(new List<StringBuilder> { text });
                text.Append('a');
            },
            "in a writer" => () =>
            {
                var text = new StringBuilder();
                Share(new StringWriter(text));
                text.Append('a');
            },
            "in an XML writer" => () =>
            {
                var text = new StringBuilder();
                Share(XmlWriter.Create(text));
                text.Append('a');
            },
            "with one of its methods" => () =>
            {
                var writer = new StringWriter();
                Share<Action<string>>(writer.Write);
                writer.Write('a');
            },
            "through its buffer" => () =>
            {
                var stream = new MemoryStream();
                for (var i = 0; i < 2; i++)
                {
                    Share(stream.GetBuffer());
                }
            },
            "through an enumerator" => () =>
            {
                var text = new StringBuilder();
                for (var i = 0; i < 2; i++)
                {
                    Share(text.GetChunks().GetEnumerator());
                }
            },
            "through a part of its buffer" => () =>
            {
                var stream = new MemoryStream();
                for (var i = 0; i < 2; i++)
                {
                    stream.TryGetBuffer(out var buffer);
                    Share(buffer);
                }
            },
            "to an async stream" => () =>
            {
                var stream = new MemoryStream();
                Share(JsonSerializer.DeserializeAsyncEnumerable<int>(stream));
                stream.WriteByte(1);
            },
            "to another object" => () =>
            {
                var stream = new MemoryStream();
                Share(new ZipArchive(stream, ZipArchiveMode.Create));
                stream.WriteByte(1);
            },
            "not at all" => () =>
            {
                var text = new StringBuilder();
                text.Append('a');
            },
            _ => throw new ArgumentOutOfRangeException(nameof(how), how, null),
        };
        use();
    }
}
