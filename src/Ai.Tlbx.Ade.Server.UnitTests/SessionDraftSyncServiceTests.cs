using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class SessionDraftSyncServiceTests
{
    [Fact]
    public void UpsertBroadcastsDraftWithAttachmentsAndClearRemovesIt()
    {
        var service = new SessionDraftSyncService();
        var events = new List<SessionPromptDraftDto>();
        service.OnDraftChanged += events.Add;

        var saved = service.Upsert("sess-1", new SessionPromptDraftUpsertRequestDto
        {
            SourceClientId = "tab-a",
            ComposerDraftJson = "{\"parts\":[{\"kind\":\"text\",\"text\":\"Half-written prompt\"}]}",
            Attachments =
            [
                new SessionPromptDraftAttachmentDto
                {
                    Id = "att-1",
                    Kind = "image",
                    UploadedPath = @"Q:\repos\Jpa\.tlbx\uploads\shot.png",
                    DisplayName = "shot.png",
                    MimeType = "image/png",
                    SizeBytes = 1234
                }
            ]
        });

        Assert.Equal(1, saved.Revision);
        Assert.Equal("tab-a", saved.SourceClientId);
        Assert.Single(saved.Attachments);
        Assert.Single(service.GetSnapshot(["sess-1"]));
        Assert.Single(events);

        var cleared = service.Clear("sess-1", "tab-b");
        Assert.Equal(2, cleared.Revision);
        Assert.Null(cleared.ComposerDraftJson);
        Assert.Empty(cleared.Attachments);
        Assert.Empty(service.GetSnapshot(["sess-1"]));
        Assert.Equal(2, events.Count);
    }

    [Fact]
    public void RemoveSessionPrunesStoredDraft()
    {
        var service = new SessionDraftSyncService();
        service.Upsert("sess-2", new SessionPromptDraftUpsertRequestDto
        {
            SourceClientId = "tab-a",
            ComposerDraftJson = "{\"parts\":[{\"kind\":\"text\",\"text\":\"Draft\"}]}"
        });
        Assert.NotNull(service.GetDraft("sess-2"));

        service.RemoveSession("sess-2");
        Assert.Null(service.GetDraft("sess-2"));
    }
}
