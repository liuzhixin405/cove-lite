using System.Threading.Channels;

namespace AgentDemo.Tests.TestSupport;

/// <summary>
/// A one-way in-memory byte pipe for tests: what is written to <see cref="Writer"/> can be read from <see cref="Reader"/>.
/// Disposing the writer ends the pipe (the reader then returns 0). Reads honour cancellation.
/// </summary>
internal sealed class MemoryPipe
{
    private readonly Channel<byte[]> _channel = Channel.CreateUnbounded<byte[]>();

    public MemoryPipe()
    {
        Writer = new WriteStream(_channel.Writer);
        Reader = new ReadStream(_channel.Reader);
    }

    public Stream Writer { get; }

    public Stream Reader { get; }

    /// <summary>Two pipes that make a conversation: what one side writes the other side reads.</summary>
    public static (Stream ClientInput, Stream ClientOutput, Stream ServerInput, Stream ServerOutput) CreateDuplex()
    {
        var toServer = new MemoryPipe();
        var toClient = new MemoryPipe();
        return (toClient.Reader, toServer.Writer, toServer.Reader, toClient.Writer);
    }

    private sealed class WriteStream : Stream
    {
        private readonly ChannelWriter<byte[]> _writer;

        public WriteStream(ChannelWriter<byte[]> writer) => _writer = writer;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (!_writer.TryWrite(buffer.AsSpan(offset, count).ToArray()))
            {
                throw new IOException("The pipe is closed.");
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_writer.TryWrite(buffer.ToArray()))
            {
                throw new IOException("The pipe is closed.");
            }

            return ValueTask.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            _writer.TryComplete();
            base.Dispose(disposing);
        }
    }

    private sealed class ReadStream : Stream
    {
        private readonly ChannelReader<byte[]> _reader;
        private byte[] _current = [];
        private int _position;

        public ReadStream(ChannelReader<byte[]> reader) => _reader = reader;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_position >= _current.Length)
            {
                if (!await _reader.WaitToReadAsync(cancellationToken))
                {
                    return 0;
                }

                if (_reader.TryRead(out var next))
                {
                    _current = next;
                    _position = 0;
                }
            }

            var count = Math.Min(buffer.Length, _current.Length - _position);
            _current.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
