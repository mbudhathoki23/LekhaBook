using Microsoft.EntityFrameworkCore;
using RudhraLekha.Contracts;
using RudhraLekha.Testing;

namespace RudhraLekha.Api.IntegrationTests;

public sealed partial class DeviceSyncTests
{
    [PostgresFact]
    public async Task An_oversized_device_receipt_stops_at_the_byte_limit_without_spooling_the_rest()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        phone.GoOffline();
        var entry = await phone.AddAsync("PaymentIn", 40m, phone.Party, phone.Cash);
        using var stream = new NonSeekableFile(UploadRules.MaxAttachmentBytes + 10_000);

        var reply = await phone.Files.UploadAttachmentAsync(phone.CompanyId, stream, "bill.jpg", "image/jpeg", entry.Id);

        Assert.False(reply.Ok);
        Assert.InRange(stream.ReadBytes, 1, UploadRules.MaxAttachmentBytes + 1);
        Assert.True(stream.CanRead);
        await using var db = phone.Databases.CreateDbContext();
        Assert.False(await db.Attachments.AnyAsync());
    }

    [PostgresFact]
    public async Task An_oversized_logo_stops_at_the_limit_and_leaves_ownership_with_the_caller()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        using var stream = new NonSeekableFile(UploadRules.MaxLogoBytes + 10_000);
        var reply = await phone.Companies.UploadLogoAsync(phone.CompanyId, stream, "logo.jpg", "image/jpeg");
        Assert.False(reply.Ok);
        Assert.InRange(stream.ReadBytes, 1, UploadRules.MaxLogoBytes + 1);
        Assert.True(stream.CanRead);
    }

    private sealed class NonSeekableFile(long size) : MemoryStream(new byte[size])
    {
        public override bool CanSeek => false;
        public long ReadBytes => base.Position;
    }

    [PostgresFact]
    public async Task A_lost_response_after_the_server_commits_a_receipt_does_not_duplicate_it()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        phone.GoOffline();
        var entry = await phone.AddAsync("PaymentIn", 40m, phone.Party, phone.Cash);
        using var stream = new MemoryStream(Jpeg);
        var upload = await phone.Files.UploadAttachmentAsync(phone.CompanyId, stream, "bill.jpg", "image/jpeg", entry.Id);
        Assert.True(upload.Ok);
        phone.Cable.DropUploadReply = true;
        await phone.SyncAsync();
        Assert.False(phone.Cable.DropUploadReply);
        Assert.Single(await phone.ServerGetAsync<List<AttachmentDto>>($"attachments?transactionId={entry.Id}"));

        await phone.SyncAsync();

        var receipt = Assert.Single(await phone.ServerGetAsync<List<AttachmentDto>>($"attachments?transactionId={entry.Id}"));
        Assert.Equal(receipt.Id, Assert.Single((await phone.Files.GetAttachmentsAsync(phone.CompanyId, entry.Id)).Value!).Id);
        Assert.Equal(0, phone.Engine.PendingCount);
        phone.GoOffline();
        Assert.Equal(Jpeg, (await phone.Files.GetContentAsync(phone.CompanyId, receipt.Id)).Value!.Content);
    }

    [PostgresFact]
    public Task A_receipt_deleted_while_uploading_stays_deleted_after_sync() => DeleteDuringUploadAsync(loseReply: false);

    [PostgresFact]
    public Task A_receipt_deleted_while_uploading_stays_deleted_after_a_lost_response() => DeleteDuringUploadAsync(loseReply: true);

    private async Task DeleteDuringUploadAsync(bool loseReply)
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        phone.GoOffline();
        var entry = await phone.AddAsync("PaymentIn", 40m, phone.Party, phone.Cash);
        using var stream = new MemoryStream(Jpeg);
        var upload = await phone.Files.UploadAttachmentAsync(phone.CompanyId, stream, "bill.jpg", "image/jpeg", entry.Id);
        Assert.True(upload.Ok);
        phone.Cable.DropUploadReply = loseReply;
        await phone.WhilePushingAsync(async () =>
        {
            Assert.True((await phone.Files.DeleteAttachmentAsync(phone.CompanyId, upload.Value!.Id)).Ok);
        }, path: "/attachments");

        Assert.Empty((await phone.Files.GetAttachmentsAsync(phone.CompanyId, entry.Id)).Value!);
        await phone.SyncAsync();

        Assert.Empty(await phone.ServerGetAsync<List<AttachmentDto>>($"attachments?transactionId={entry.Id}"));
        Assert.Empty((await phone.Files.GetAttachmentsAsync(phone.CompanyId, entry.Id)).Value!);
        Assert.Equal(0, phone.Engine.PendingCount);
        Assert.Empty(phone.ReceiptPaths);
    }

    [PostgresFact]
    public async Task A_server_deletion_removes_its_local_receipt_file_after_the_download_commits()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        phone.GoOffline();
        var entry = await phone.AddAsync("PaymentIn", 40m, phone.Party, phone.Cash);
        using var stream = new MemoryStream(Jpeg);
        Assert.True((await phone.Files.UploadAttachmentAsync(phone.CompanyId, stream, "bill.jpg", "image/jpeg", entry.Id)).Ok);
        await phone.SyncAsync();
        var receipt = Assert.Single((await phone.Files.GetAttachmentsAsync(phone.CompanyId, entry.Id)).Value!);
        Assert.Single(phone.ReceiptPaths);
        (await phone.Server.DeleteAsync($"/api/companies/{phone.CompanyId}/attachments/{receipt.Id}")).EnsureSuccessStatusCode();
        await phone.SyncAsync();
        Assert.Empty((await phone.Files.GetAttachmentsAsync(phone.CompanyId, entry.Id)).Value!);
        Assert.Empty(phone.ReceiptPaths);
        await using var db = phone.Databases.CreateDbContext();
        Assert.False(await db.LocalAttachmentFiles.AnyAsync());
    }

    [PostgresFact]
    public async Task Equal_name_and_size_do_not_merge_two_different_receipts()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        phone.GoOffline();
        var entry = await phone.AddAsync("PaymentIn", 60m, phone.Party, phone.Cash);
        using var local = new MemoryStream(Jpeg);
        Assert.True((await phone.Files.UploadAttachmentAsync(phone.CompanyId, local, "bill.jpg", "image/jpeg", entry.Id)).Ok);
        phone.Cable.BlockUploads = true;
        await phone.SyncAsync();
        phone.Cable.BlockUploads = false;
        var other = Jpeg.ToArray();
        other[^1]++;
        await UploadReceiptAsync(phone, entry.Id, other);

        await phone.Engine.SyncNowAsync();
        var receipts = await phone.ServerGetAsync<List<AttachmentDto>>($"attachments?transactionId={entry.Id}");
        Assert.Equal(2, receipts.Count);
        var bytes = await Task.WhenAll(receipts.Select(r =>
            phone.Server.GetByteArrayAsync($"/api/companies/{phone.CompanyId}/attachments/{r.Id}")));
        Assert.Contains(bytes, b => b.SequenceEqual(Jpeg));
        Assert.Contains(bytes, b => b.SequenceEqual(other));
        Assert.Equal(0, phone.Engine.PendingCount);
    }

    private static async Task UploadReceiptAsync(Phone phone, Guid transactionId, byte[] bytes)
    {
        using var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new("image/jpeg");
        content.Add(file, "file", "bill.jpg");
        content.Add(new StringContent(transactionId.ToString()), "transactionId");
        (await phone.Server.PostAsync($"/api/companies/{phone.CompanyId}/attachments", content)).EnsureSuccessStatusCode();
    }

    [PostgresFact]
    public async Task A_photo_the_server_already_has_is_not_uploaded_again()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        phone.GoOffline();
        var entry = await phone.AddAsync("PaymentIn", 60m, phone.Party, phone.Cash);
        using (var photo = new MemoryStream(Jpeg))
        {
            Assert.True((await phone.Files.UploadAttachmentAsync(phone.CompanyId, photo, "bill.jpg", "image/jpeg", entry.Id)).Ok);
        }

        // The entry goes up, then the photo reaches the server but the phone never records the answer.
        phone.GoOnline();
        phone.Cable.BlockUploads = true;
        await phone.Engine.SyncNowAsync();
        phone.Cable.BlockUploads = false;
        await UploadReceiptAsync(phone, entry.Id, Jpeg);

        await phone.Engine.SyncNowAsync();

        Assert.Single(await phone.ServerGetAsync<List<AttachmentDto>>($"attachments?transactionId={entry.Id}"));
        Assert.Single((await phone.Files.GetAttachmentsAsync(phone.CompanyId, entry.Id)).Value!);
    }
}
