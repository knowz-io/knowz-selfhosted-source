using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Knowz.Core.Configuration;
using Knowz.Core.Entities;
using Knowz.Core.Interfaces;
using Knowz.Core.Portability;
using Knowz.SelfHosted.API.Endpoints;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Knowz.SelfHosted.Infrastructure.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSec.Cryptography;
using NSubstitute;
namespace Knowz.SelfHosted.Tests;
public sealed partial class SelfHostedGraphStoreTests
{
    [PostgresTheory]
    [InlineData("ordinary")][InlineData("protected-content")][InlineData("encrypted")][InlineData("all-owners")][InlineData("late-membership")][InlineData("late-current")][InlineData("retired-write")]
    public async Task LocalAiNativeOriginalGenerationConsentIsUnsavedThenExplicitCasPreservesHistory(string mode)
    {
        var connection=new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("KNOWZ_TEST_POSTGRES"));Assert.True(connection.Host is "127.0.0.1" or "localhost" && connection.Port==18460);connection.Database="postgres";connection.Pooling=false;
        await using var admin=new NpgsqlConnection(connection.ConnectionString);await admin.OpenAsync();var name="kc_local_ai_"+Guid.NewGuid().ToString("N");await using(var create=new NpgsqlCommand($"CREATE DATABASE \"{name}\"",admin))await create.ExecuteNonQueryAsync();connection.Database=name;
        var tenant=Substitute.For<ITenantProvider>();tenant.TenantId.Returns(Guid.NewGuid());var actorProvider=Substitute.For<IPortableActorProvider>();actorProvider.ActorId.Returns(Guid.NewGuid());
        var options=new DbContextOptionsBuilder<SelfHostedDbContext>().UseNpgsql(connection.ConnectionString,o=>o.EnableRetryOnFailure()).Options;var directory=Path.Combine(Path.GetTempPath(),name);
        var storage=new LocalFileStorageProvider(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{["Storage:Local:RootPath"]=directory}).Build(),NullLogger<LocalFileStorageProvider>.Instance);
        try
        {
            await using var db=new SelfHostedDbContext(options,tenant,actorProvider);await db.Database.MigrateAsync();db.Tenants.Add(new(){Id=tenant.TenantId,Name=name,Slug=name});var user=new User{Id=actorProvider.ActorId!.Value,TenantId=tenant.TenantId,Username=name,IsActive=true,Role=Knowz.Core.Enums.UserRole.Admin};db.Users.Add(user);await db.SaveChangesAsync();var membership=new UserTenantMembership{TenantId=tenant.TenantId,UserId=user.Id,IsActive=true,Role=user.Role};db.UserTenantMemberships.Add(membership);await db.SaveChangesAsync();
            var source=await FieldHistoryFixtureAsync();var encrypted=mode=="encrypted";var protectedContent=mode=="protected-content";
            if(protectedContent){var original=source.Data.KnowledgeItems.Single();var fields=JsonNode.Parse(original.EncryptedFieldsJson!)!;fields["fields"]!["content"]=fields["fields"]!["title"]!.DeepClone();fields["fields"]!.AsObject().Remove("title");original.EncryptedFieldsJson=fields.ToJsonString();original.Content="";original.Title="Ordinary owner with protected content";source.PayloadKeyReferences!.Single(r=>r.OwnerKind=="knowledge").FieldName="content";}
            if(encrypted){var json=new JsonSerializerOptions(JsonSerializerDefaults.Web);json.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());source=JsonSerializer.Deserialize<PortableExportPackage>(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"Fixtures","portable-graph-v1.json")),json)!;}
            using var nextKey=Key.Create(KeyAgreementAlgorithm.X25519);var publicKey=nextKey.PublicKey.Export(KeyBlobFormat.RawPublicKey);var nextFingerprint=Convert.ToHexStringLower(SHA256.HashData(publicKey));var previous=source.CryptoKeyCatalog!.Single();previous.SourceLifecycle="retired";previous.Lifecycle="retired";
            source.CryptoKeyCatalog!.Add(new(){ContextId=previous.ContextId,Generation=2,Fingerprint=nextFingerprint,PublicKey=Convert.ToBase64String(publicKey),Lifecycle="active",SourceLifecycle="active",KeyType="x25519",Custody="customer-held-public-only"});
            var graph=new SelfHostedGraphStore(db,tenant,new(db,tenant,storage,NullLogger<PortableImportService>.Instance),new(db,tenant,storage,Options.Create(new SelfHostedOptions()),NullLogger<PortableExportService>.Instance),storage);var access=new VaultAccessService(db);using var signer=ECDsa.Create(ECCurve.NamedCurves.nistP256);using var archive=new MemoryStream();var receipt=await KnowzArchiveWriter.WriteAsync(archive,[source],null,new(){SigningKey=signer,SourceSnapshot="local-ai-native"});archive.Position=0;using var coordinator=new ArchiveImportCoordinator();var adapter=new SelfHostedArchiveImportAdapter(db,tenant,graph,access);var actor=new ArchiveActor(tenant.TenantId,user.Id.ToString());var plan=await coordinator.CreatePlanAsync(archive,actor,new(){ExpectedSignerFingerprint=receipt.SignerFingerprint,IdempotencyKey="local-ai-native"},adapter);await coordinator.CommitAsync(plan.PlanId,actor,adapter);
            var item=encrypted?(await db.ShSealedKnowledge.SingleAsync()).KnowledgeId:(await db.KnowledgeItems.SingleAsync()).Id;var vault=await db.KnowledgeVaults.Where(v=>v.KnowledgeId==item).Select(v=>v.VaultId).SingleAsync();var lifecycle=new SelfHostedSealedStore(db,tenant,NullLogger<SelfHostedSealedStore>.Instance);var catalog=(await lifecycle.GetCatalogAsync(vault,default))!;var selected=catalog.Keys.Single(k=>k.Generation==2);Assert.True((await lifecycle.SelectPrimaryAsync(vault,selected.ContextId,selected.Fingerprint,catalog.Revision,default,2)).Ok);
            user.Role=Knowz.Core.Enums.UserRole.User;membership.Role=user.Role;db.UserPermissions.Add(new(){TenantId=tenant.TenantId,UserId=user.Id,HasAllVaultsAccess=false});db.UserVaultAccess.Add(new(){TenantId=tenant.TenantId,UserId=user.Id,VaultId=vault,CanRead=true,CanWrite=true});
            if(mode=="all-owners"){var other=new Vault{TenantId=tenant.TenantId,Name="Other authoritative owner"};db.Vaults.Add(other);db.KnowledgeVaults.Add(new(){KnowledgeId=item,VaultId=other.Id});}await db.SaveChangesAsync();
            // Every request has its own context. This one still tracks the key choice from before SelectPrimaryAsync.
            db.ChangeTracker.Clear();
            var model=new HttpLocalModel();var builder=WebApplication.CreateBuilder();builder.WebHost.UseTestServer();builder.Configuration["PortableLocalAi:Enabled"]="true";builder.Configuration["OpenAiCompatible:Endpoint"]="http://127.0.0.1:11434/v1/";builder.Configuration["OpenAiCompatible:ChatModel"]="synthetic-model";builder.Configuration["PortableLocalAi:AllowedAddresses:0"]="127.0.0.1";builder.Services.AddSingleton(db);builder.Services.AddSingleton(lifecycle);builder.Services.AddSingleton(graph);builder.Services.AddSingleton(new SelfHostedSealedFiles(db,tenant,lifecycle,storage));builder.Services.AddSingleton<IVaultAccessService>(access);builder.Services.AddSingleton<LocalAiPolicy>();builder.Services.AddSingleton<LocalAiConsentStore>();builder.Services.AddSingleton<ILocalAiTransport>(model);builder.Services.AddScoped<LocalAiSessionService>();
            await using var app=builder.Build();app.Use(async(http,next)=>{http.User=new(new ClaimsIdentity([new(ClaimTypes.NameIdentifier,user.Id.ToString()),new("tenantId",tenant.TenantId.ToString()),new(ClaimTypes.Role,"User")],"fixture"));await next();});app.MapEncryptedVaultEndpoints();await app.StartAsync();using var client=app.GetTestClient();
            using var policy=await client.GetAsync($"/api/v1/encrypted/items/{item}/ai-session-policy?vaultId={vault}");if(mode=="all-owners"){Assert.Equal(HttpStatusCode.Forbidden,policy.StatusCode);Assert.Equal(0,model.Calls);return;}Assert.Equal(HttpStatusCode.OK,policy.StatusCode);var descriptor=await policy.Content.ReadFromJsonAsync<JsonElement>();var revision=descriptor.GetProperty("itemRevision").GetString()!;Assert.Equal(encrypted?"encrypted":"ordinary",descriptor.GetProperty("bodyMode").GetString());
            var before=await client.GetFromJsonAsync<JsonObject>($"/api/v1/vaults/{vault}/encryption/payloads/knowledge/{item}");var exactBefore=before!["record"]!.ToJsonString();var originalRefs=before["payloadKeyReferences"]!.ToJsonString();var originalFields=before["record"]!["encryptedFieldsJson"]!.GetValue<string>();Assert.Equal("knowledge:title",DecryptOriginalAiField(originalFields,protectedContent));
            using var challengeRequest=new HttpRequestMessage(HttpMethod.Post,$"/api/v1/encrypted/items/{item}/ai-session-challenges"){Content=JsonContent.Create(new{vaultId=vault,operation="amend-body",contextId=selected.ContextId,fingerprint=mode=="retired-write"?previous.Fingerprint:selected.Fingerprint,generation=mode=="retired-write"?1:2,providerPolicyRevision=descriptor.GetProperty("provider").GetProperty("policyRevision").GetString(),inputSha256=AiDigest("PRIVATE_INPUT"),instructionSha256=AiDigest("Improve")})};challengeRequest.Headers.TryAddWithoutValidation("If-Match",revision);using var challengeResponse=await client.SendAsync(challengeRequest);if(mode=="retired-write"){Assert.Equal(HttpStatusCode.Conflict,challengeResponse.StatusCode);Assert.Equal(0,model.Calls);return;}Assert.Equal(HttpStatusCode.OK,challengeResponse.StatusCode);var challenge=await challengeResponse.Content.ReadFromJsonAsync<JsonElement>();Assert.Equal(2,challenge.GetProperty("consentBinding").GetProperty("owner").GetProperty("generation").GetInt32());
            if(mode.StartsWith("late-"))model.DuringCall=async()=>{await using var other=new SelfHostedDbContext(options,tenant,actorProvider);if(mode=="late-membership")(await other.UserTenantMemberships.SingleAsync()).IsActive=false;else (await other.KnowledgeItems.SingleAsync(k=>k.Id==item)).Content="Concurrent winner";await other.SaveChangesAsync();};
            using var response=await AiRunAsync(client,item,vault,challenge.GetProperty("challengeId").GetGuid(),revision);if(mode.StartsWith("late-")){Assert.Contains(response.StatusCode,new[]{HttpStatusCode.Forbidden,HttpStatusCode.Conflict});Assert.DoesNotContain("PRIVATE_GENERATED_RESULT",await response.Content.ReadAsStringAsync());Assert.Equal(1,model.Calls);return;}Assert.Equal(HttpStatusCode.OK,response.StatusCode);var draft=await response.Content.ReadFromJsonAsync<JsonElement>();Assert.False(draft.GetProperty("saved").GetBoolean());var afterDraft=await client.GetFromJsonAsync<JsonObject>($"/api/v1/vaults/{vault}/encryption/payloads/knowledge/{item}");Assert.Equal(exactBefore,afterDraft!["record"]!.ToJsonString());Assert.Equal(originalRefs,afterDraft["payloadKeyReferences"]!.ToJsonString());
            var record=before["record"]!.DeepClone().AsObject();var refs=before["payloadKeyReferences"]!.DeepClone().AsArray();var body=draft.GetProperty("content").GetString()!;
            if(protectedContent){var fields=JsonNode.Parse(EncryptCurrentTitle(body,selected.PublicKey))!;fields["fields"]!["content"]=fields["fields"]!["title"]!.DeepClone();fields["fields"]!.AsObject().Remove("title");record["encryptedFieldsJson"]=fields.ToJsonString();var reference=refs.Single(r=>r!["fieldName"]!.GetValue<string>()=="content")!;reference["fingerprint"]=selected.Fingerprint;reference["generation"]=2;}
            else if(!encrypted)record["content"]=body;else{var reference=refs.Single(r=>r!["role"]!.GetValue<string>()=="body")!;var binding=reference["originalBindingId"]!.GetValue<Guid>();var envelope=ShCustodyCanaryCrypto.Encrypt(selected.PublicKey,Encoding.UTF8.GetBytes(body),binding);record["ciphertext"]=envelope.Ciphertext;record["encryptedDek"]=envelope.WrappedDek;record["encryptedDekNonce"]=envelope.DekNonce;record["dekNonce"]=envelope.DekNonce;record["ephemeralPublicKey"]=envelope.EphemeralPublicKey;record["contentNonce"]=envelope.ContentNonce;record["envelopeVersion"]=2;record["encryptionKeyRef"]=null;reference["fingerprint"]=selected.Fingerprint;reference["generation"]=2;}
            using var save=new HttpRequestMessage(HttpMethod.Put,$"/api/v1/encrypted/items/{item}"){Content=JsonContent.Create(new{vaultId=vault,record,payloadKeyReferences=refs})};save.Headers.TryAddWithoutValidation("If-Match",revision);using var saved=await client.SendAsync(save);Assert.Equal(HttpStatusCode.OK,saved.StatusCode);var current=await client.GetFromJsonAsync<JsonObject>($"/api/v1/vaults/{vault}/encryption/payloads/knowledge/{item}");if(!protectedContent)Assert.Equal(originalFields,current!["record"]!["encryptedFieldsJson"]!.GetValue<string>());Assert.Equal("knowledge:title",DecryptOriginalAiField(originalFields,protectedContent));if(!encrypted){Assert.Equal(protectedContent?"":body,current!["record"]!["content"]!.GetValue<string>());if(protectedContent){Assert.Equal(body,DecryptAiContentField(current["record"]!["encryptedFieldsJson"]!.GetValue<string>(),nextKey));Assert.Contains(current["payloadKeyReferences"]!.AsArray(),r=>r!["fieldName"]!.GetValue<string>()=="content"&&r["generation"]!.GetValue<int>()==2);}else Assert.Equal(originalRefs,current["payloadKeyReferences"]!.ToJsonString());Assert.Equal(2,await db.KnowledgeVersions.CountAsync());}else{Assert.NotEqual(exactBefore,current["record"]!.ToJsonString());Assert.Contains(current["payloadKeyReferences"]!.AsArray(),r=>r!["role"]!.GetValue<string>()=="body"&&r["generation"]!.GetValue<int>()==2);}
            var output=await new SelfHostedArchiveExportService(db,tenant,graph,new EphemeralDataProtectionProvider()).ExportAsync(new(){Type=ExportScopeType.Vault,VaultIds=[vault]},false,default);await using(output.Stream){using var returned=await KnowzArchiveReader.OpenAsync(output.Stream,new(){ExpectedSignerFingerprint=output.Receipt.SignerFingerprint});var package=PortableGraphPackages.Combine(returned.Packages);Assert.Contains(package.PayloadKeyReferences!,r=>r.Role=="field"&&r.Generation==1&&r.Fingerprint==previous.Fingerprint);Assert.DoesNotContain("PRIVATE_GENERATED_RESULT",JsonSerializer.Serialize(package.SealedItems));Assert.Equal(previous.PublicKey,package.CryptoKeyCatalog!.Single(k=>k.Generation==1).PublicKey);if(encrypted){var restored=Assert.Single(package.SealedItems!);Assert.Equal(body,DecryptLocalAiBody(restored,nextKey));Assert.NotEmpty(package.SealedVersions!);}else{var returnedItem=Assert.Single(package.Data.KnowledgeItems);Assert.Equal(protectedContent?"":body,returnedItem.Content);if(protectedContent){Assert.Equal(body,DecryptAiContentField(returnedItem.EncryptedFieldsJson!,nextKey));var prior=Assert.Single(package.PlainVersions!,v=>v.VersionNumber==2);Assert.Equal(originalFields,PlainVersionSnapshot.ReadEncryptedFields(prior.SnapshotJson));Assert.Equal("knowledge:title",DecryptOriginalAiField(originalFields,true));}Assert.Equal(2,package.PlainVersions!.Count);}}
        }
        finally{await using var drop=new NpgsqlCommand($"DROP DATABASE \"{name}\" WITH (FORCE)",admin);await drop.ExecuteNonQueryAsync();if(Directory.Exists(directory))Directory.Delete(directory,true);}
    }
    private static string DecryptOriginalAiField(string fields,bool protectedContent)
    {
        if(!protectedContent)return DecryptCurrentField(fields);
        var sidecar=JsonNode.Parse(fields)!;sidecar["fields"]!["title"]=sidecar["fields"]!["content"]!.DeepClone();return DecryptCurrentField(sidecar.ToJsonString());
    }
    private static string DecryptAiContentField(string fields,Key key)
    {
        var field=JsonNode.Parse(fields)!["fields"]!["content"]!;
        return DecryptLocalAiBody(new(){Ciphertext=field["ciphertext"]!.GetValue<string>(),EncryptedDek=field["encryptedDek"]!.GetValue<string>(),EncryptedDekNonce=field["dekNonce"]!.GetValue<string>(),ContentNonce=field["contentNonce"]!.GetValue<string>(),EphemeralPublicKey=field["ephemeralPublicKey"]!.GetValue<string>(),EnvelopeVersion=1},key);
    }
    private static string DecryptLocalAiBody(SealedKnowledgeItem item,Key key)
    {
        var ephemeral=Convert.FromBase64String(item.EphemeralPublicKey!);using var shared=KeyAgreementAlgorithm.X25519.Agree(key,PublicKey.Import(KeyAgreementAlgorithm.X25519,ephemeral,KeyBlobFormat.RawPublicKey))!;
        var wrapping=KeyDerivationAlgorithm.HkdfSha256.DeriveBytes(shared,ephemeral,"knowz-dek-wrap-v1"u8.ToArray(),32);var dek=new byte[32];var cipher=Convert.FromBase64String(item.Ciphertext);var clear=new byte[cipher.Length-16];
        try{var wrapped=Convert.FromBase64String(item.EncryptedDek!);using(var aes=new AesGcm(wrapping,16))aes.Decrypt(Convert.FromBase64String(item.EncryptedDekNonce!),wrapped.AsSpan(0,32),wrapped.AsSpan(32),dek);using(var aes=new AesGcm(dek,16))aes.Decrypt(Convert.FromBase64String(item.ContentNonce!),cipher.AsSpan(0,clear.Length),cipher.AsSpan(clear.Length),clear,item.EnvelopeVersion==2?Encoding.UTF8.GetBytes($"knowz-msg-v2|{item.CryptoBindingId:D}|x25519-vault-public|2"):[]);return Encoding.UTF8.GetString(clear);}
        finally{CryptographicOperations.ZeroMemory(wrapping);CryptographicOperations.ZeroMemory(dek);CryptographicOperations.ZeroMemory(clear);}
    }
}
