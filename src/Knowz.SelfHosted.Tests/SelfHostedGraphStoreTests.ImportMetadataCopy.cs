using System.Text.Json;
using Knowz.SelfHosted.Application.Services;

namespace Knowz.SelfHosted.Tests;

public sealed partial class SelfHostedGraphStoreTests
{
    [Fact]
    public void ImportDataCopyOmitsOrdinaryInlineBytesAndIsolatesMutableMetadata()
    {
        var source = PlainFileVaultFixture();
        var sourceFile = Assert.Single(source.Data.FileRecords);
        var sourceKnowledge = Assert.Single(source.Data.KnowledgeItems);
        sourceFile.ExtractedText = "Readable attachment text";
        sourceFile.EncryptedFieldsJson = """{"field":"sealed metadata"}""";
        source.Data.Archives["custom"] = [JsonSerializer.SerializeToElement(new { label = "preserved" })];

        var copy = SelfHostedGraphStore.CopyImportData(source);
        var copiedFile = Assert.Single(copy.FileRecords);
        Assert.Null(copiedFile.BinaryContentBase64);
        Assert.Equal(sourceFile.Id, copiedFile.Id);
        Assert.Equal(sourceFile.ExtractedText, copiedFile.ExtractedText);
        Assert.Equal(sourceFile.EncryptedFieldsJson, copiedFile.EncryptedFieldsJson);
        Assert.Equal(sourceKnowledge.Content, Assert.Single(copy.KnowledgeItems).Content);
        Assert.Equal("preserved", Assert.Single(copy.Archives["custom"]).GetProperty("label").GetString());
        Assert.Equal(sourceFile.ExtensionData!["opaqueMetadata"].GetRawText(), copiedFile.ExtensionData!["opaqueMetadata"].GetRawText());

        var sourceVaultId = sourceFile.ExtensionData["vaultId"].GetGuid();
        copiedFile.ExtensionData["vaultId"] = JsonSerializer.SerializeToElement(Guid.NewGuid());
        Assert.Single(copiedFile.Attachments).KnowledgeId = Guid.NewGuid();
        copy.Archives["custom"].Clear();
        Assert.Equal(sourceVaultId, sourceFile.ExtensionData["vaultId"].GetGuid());
        Assert.Equal(sourceKnowledge.Id, Assert.Single(sourceFile.Attachments).KnowledgeId);
        Assert.Single(source.Data.Archives["custom"]);
        Assert.NotNull(sourceFile.BinaryContentBase64);

        var publicFile = JsonSerializer.SerializeToElement(sourceFile, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(sourceFile.BinaryContentBase64, publicFile.GetProperty("binaryContentBase64").GetString());
    }

    [Fact]
    public void SealedFileImportProjectionRetainsMetadataAndSharesTheImmutableLegacyInlineValue()
    {
        var (source, _, _) = Fixture();
        var sourceFile = Assert.Single(source.SealedFiles!);
        sourceFile.OriginalSizeBytes = 0;
        sourceFile.EncryptedFieldsJson = """{"field":"sealed metadata"}""";

        var row = SelfHostedGraphStore.CopySealedFileForImport(sourceFile);
        Assert.Same(sourceFile.BinaryContentBase64, row.BinaryContentBase64);
        Assert.Equal(sourceFile.OriginalFileId, row.OriginalFileId);
        Assert.Equal(sourceFile.CryptoBindingId, row.CryptoBindingId);
        Assert.Equal(sourceFile.OriginalSizeBytes, row.OriginalSizeBytes);
        Assert.Equal(sourceFile.EncryptedFieldsJson, row.EncryptedFieldsJson);
        Assert.Equal(sourceFile.EncryptedDek, row.EncryptedDek);

        row.BinaryContentBase64 = null;
        Assert.NotNull(sourceFile.BinaryContentBase64);
    }
}
