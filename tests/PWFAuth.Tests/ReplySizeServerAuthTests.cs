using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace PWFAuth.Tests
{
    /// <summary>
    /// 1.11.1: every reply has a size limit, 4 MB, and 24 MB on resource.php, whose file travels inside the reply. The
    /// limit comes before the signature check, so these replies are not signed. The class name ends in
    /// ServerAuthTests so tests/run-regression.py runs it in its first pass, where replies stay as they are: its signing
    /// pass reads a reply whole to sign it, which would hide what the client reads
    /// </summary>
    public class ReplySizeServerAuthTests
    {
        private const int MB = 1024 * 1024;

        private static PwfClient Client(HttpClient http) => new PwfClient(new PwfClientOptions { AppSecret = new string('a', 64) }, http);

        private static HttpResponseMessage Bytes(int count) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[count]) };

        private static async Task<Exception> Call(Func<RecordedRequest, HttpResponseMessage> respond, Func<PwfClient, Task> call)
        {
            using (var http = new HttpClient(new FakeHandler(respond)))
            using (PwfClient client = Client(http))
            {
                return await Assert.ThrowsAnyAsync<Exception>(() => call(client));
            }
        }

        private static void TooLarge(Exception e)
        {
            Assert.IsType<PwfSecurityException>(e);
            Assert.Contains("too large", e.Message);
        }

        [Fact]
        public async Task AReplyOver4MB_IsRefusedFromItsContentLength()
        {
            TooLarge(await Call(_ => Bytes(4 * MB + 1), c => c.GetAppInfoAsync()));
        }

        [Fact]
        public async Task AReplyOfExactly4MB_IsRead_AndThenItsSignatureChecked()
        {
            Exception e = await Call(_ => Bytes(4 * MB), c => c.GetAppInfoAsync());
            Assert.IsType<PwfSecurityException>(e);
            Assert.DoesNotContain("too large", e.Message);
        }

        [Fact]
        public async Task AReplyStreamingPast4MB_IsRefused_AndTheRestNeverRead()
        {
            var stream = new EndlessStream(64 * MB);
            TooLarge(await Call(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) }, c => c.GetAppInfoAsync()));
            Assert.Null(new StreamContent(new EndlessStream(1)).Headers.ContentLength);   // no Content-Length to go by
            Assert.True(stream.Served <= 4 * MB + 81920, "read " + stream.Served + " bytes");
        }

        [Fact]
        public async Task TheResourceReply_HasItsOwn24MBLimit()
        {
            var body = new Dictionary<string, object?> { ["session_id"] = "s", ["name"] = "big.pak" };
            Exception e = await Call(_ => Bytes(5 * MB), c => c.PostEnvelopeAsync("/api/auth/resource.php", body));
            Assert.IsType<PwfSecurityException>(e);
            Assert.DoesNotContain("too large", e.Message);   // read, then refused for its signature
            TooLarge(await Call(_ => Bytes(24 * MB + 1), c => c.PostEnvelopeAsync("/api/auth/resource.php", body)));
        }

        /// <summary>A body of unknown length (not seekable), served in pieces and counted</summary>
        private sealed class EndlessStream : Stream
        {
            private readonly long _total;
            public EndlessStream(long total) { _total = total; }
            public long Served { get; private set; }
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => Served; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count)
            {
                int n = (int)Math.Min(Math.Min(count, 65536), _total - Served);
                Array.Clear(buffer, offset, n);
                Served += n;
                return n;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                return Task.FromResult(Read(buffer, offset, count));
            }
        }
    }
}
