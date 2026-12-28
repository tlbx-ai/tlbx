using Ai.Tlbx.Ade.Server.Services.Voice;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class RecordingStoreTests
{
    [Fact]
    public void ChunkedUpload_PersistsAudioIdempotentlyUpdatesTranscriptAndDeletes()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"tlbx-rec-{Guid.NewGuid():N}");
        try
        {
            var store = new RecordingStore(tempDir);
            var start = store.StartUpload(new RecordingUploadStartRequest
            {
                Id = "watch_20261226_001500",
                Title = "Standup Sync",
                FileName = "standup.m4a",
                ContentType = "audio/mp4",
                DurationSeconds = 185,
                Source = "watch"
            });

            Assert.False(start.AlreadyExists);
            Assert.Equal("watch_20261226_001500", start.RecordingId);

            byte[] chunk1 = [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70];
            byte[] chunk2 = [0x4D, 0x34, 0x41, 0x20, 0x00, 0x00, 0x00, 0x00];
            var p1 = store.AppendChunk(start.UploadId, chunk1);
            var p2 = store.AppendChunk(start.UploadId, chunk2);
            Assert.Equal(8, p1.ReceivedBytes);
            Assert.Equal(16, p2.ReceivedBytes);

            var entry = store.CompleteUpload(start.UploadId);
            Assert.Equal("Standup Sync", entry.Title);
            Assert.Equal(16, entry.SizeBytes);
            Assert.Equal(185, entry.DurationSeconds);
            Assert.Equal("audio/mp4", entry.ContentType);

            // Re-starting upload with the same ID returns AlreadyExists without duplicating
            var dup = store.StartUpload(new RecordingUploadStartRequest { Id = "watch_20261226_001500" });
            Assert.True(dup.AlreadyExists);
            Assert.Equal(entry.Id, dup.Recording?.Id);
            Assert.Single(store.List());

            // Audio stream matches concatenated chunks byte-for-byte
            var (stream, opened) = store.OpenAudio(entry.Id);
            using (stream)
            {
                var bytes = new byte[16];
                Assert.Equal(16, stream.Read(bytes, 0, bytes.Length));
                Assert.Equal([.. chunk1, .. chunk2], bytes);
                Assert.Equal("standup.m4a", opened.FileName);
            }

            // Transcript update persists across reload
            var updated = store.UpdateTranscript(entry.Id, "done", "Hallo Team, los geht's.", null);
            Assert.Equal("done", updated.TranscriptStatus);
            Assert.Equal("Hallo Team, los geht's.", updated.Transcript);

            var reloaded = new RecordingStore(tempDir);
            var persisted = reloaded.Get(entry.Id);
            Assert.NotNull(persisted);
            Assert.Equal("Hallo Team, los geht's.", persisted!.Transcript);

            // Delete removes both index entry and audio file
            Assert.True(reloaded.Delete(entry.Id));
            Assert.Empty(reloaded.List());
            Assert.Throws<KeyNotFoundException>(() => reloaded.OpenAudio(entry.Id));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RecordingStore_RejectsTraversalIdsAndEmptyPayloads()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"tlbx-rec-invalid-{Guid.NewGuid():N}");
        try
        {
            var store = new RecordingStore(tempDir);
            Assert.Throws<ArgumentException>(() => store.StartUpload(new RecordingUploadStartRequest { Id = "../escape" }));
            Assert.Throws<ArgumentException>(() => store.StartUpload(new RecordingUploadStartRequest { Id = "a/b" }));

            var empty = store.StartUpload(new RecordingUploadStartRequest { Id = "empty_rec_1" });
            Assert.Throws<ArgumentException>(() => store.CompleteUpload(empty.UploadId));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
