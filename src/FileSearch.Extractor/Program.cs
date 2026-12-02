using System.Text;
using System.Text.Json;
using FileSearch.Contracts;
using FileSearch.Extractor;

Console.InputEncoding = new UTF8Encoding(false, true);
Console.OutputEncoding = new UTF8Encoding(false, true);
while (await Console.In.ReadLineAsync() is { } line)
{
    if (line.Length > 65_536) return;
    ExtractionRequest? request;
    try { request = JsonSerializer.Deserialize<ExtractionRequest>(line); }
    catch (JsonException) { return; }
    if (request == null) return;
    var result = DocumentExtractor.Extract(request);
    await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new ExtractionResponse(request.RequestId, result)));
    await Console.Out.FlushAsync();
}
