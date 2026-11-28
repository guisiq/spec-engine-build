using System.Text.Json;
using SpecEngine;
using Xunit;
namespace SpecEngine.Tests;
public sealed class StructuredToolContractTests
{
 private static JsonElement E(string json)=>JsonSerializer.Deserialize<JsonElement>(json);
 [Fact] public async Task StructuredWriteRoundTripsMultilineSpecialCharactersAndJson()
 {
  using var f=new Fixture();var broker=new ToolBroker(f.Manifest,f.Manifest.Specs[0],Role.Implementer,new Store(f.Root),"roundtrip");var content="primeira linha\r\n\"aspas\" e barra "+"\\"+" caminho\nUnicode: coração 日本語 😀\n{\"item\":[1,\"x\"]}";var args=JsonSerializer.SerializeToElement(new{path="src/round-trip.txt",content});await broker.CallStructuredAsync("files.write",args,default);Assert.Equal(content,File.ReadAllText(Path.Combine(f.Root,"src","round-trip.txt")));var read=await broker.CallStructuredAsync("files.read",JsonSerializer.SerializeToElement(new{path="src/round-trip.txt",limit=32000,force=true}),default);Assert.Equal(content,Json.Decode<JsonElement>(read).GetProperty("content").GetString());
 }
 [Fact] public async Task StructuredCallRejectsMissingUnknownMalformedAndInventedTools()
 {
  using var f=new Fixture();var b=new ToolBroker(f.Manifest,f.Manifest.Specs[0],Role.Implementer,new Store(f.Root),"invalid");
  await Assert.ThrowsAsync<InvalidDataException>(()=>b.CallStructuredAsync("files.write",E("{\"content\":\"x\"}"),default));await Assert.ThrowsAsync<InvalidDataException>(()=>b.CallStructuredAsync("files.write",E("{\"path\":\"src/x\",\"content\":\"x\",\"extra\":true}"),default));await Assert.ThrowsAsync<InvalidDataException>(()=>b.CallStructuredAsync("files.read",E("{\"path\":7}"),default));await Assert.ThrowsAsync<InvalidDataException>(()=>b.CallStructuredAsync("orchestrator.describe",E("{\"alias\":true}"),default));await Assert.ThrowsAsync<InvalidDataException>(()=>b.CallStructuredAsync("engine/files.write",E("{}"),default));
 }
 [Fact] public async Task StructuredCallsKeepBrokerRoleAndPathPolicies()
 {
  using var f=new Fixture();var reader=new ToolBroker(f.Manifest,f.Manifest.Specs[0],Role.Reviewer,new Store(f.Root),"reader");await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>reader.CallStructuredAsync("files.write",E("{\"path\":\"src/x\",\"content\":\"x\"}"),default));var writer=new ToolBroker(f.Manifest,f.Manifest.Specs[0],Role.Implementer,new Store(f.Root),"writer");await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>writer.CallStructuredAsync("files.write",E("{\"path\":\"../outside\",\"content\":\"x\"}"),default));
 }
 [Fact] public void CatalogExposesExactMachineReadableSchemasAndEmptyObject()
 {
  using var f=new Fixture();var b=new ToolBroker(f.Manifest,f.Manifest.Specs[0],Role.Implementer,new Store(f.Root),"schema");var tools=Json.Decode<JsonElement>(Json.Encode(b.DescribeStructured())).GetProperty("tools").EnumerateArray().ToArray();var write=tools.Single(t=>t.GetProperty("name").GetString()=="files.write");Assert.Equal("object",write.GetProperty("argumentsSchema").GetProperty("type").GetString());Assert.False(write.GetProperty("argumentsSchema").GetProperty("additionalProperties").GetBoolean());var empty=tools.Single(t=>t.GetProperty("name").GetString()=="orchestrator.describe").GetProperty("argumentsSchema");Assert.Empty(empty.GetProperty("properties").EnumerateObject());
 }
}
