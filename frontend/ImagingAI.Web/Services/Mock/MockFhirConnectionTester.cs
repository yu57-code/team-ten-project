using ImagingAI.Web.Models;
using ImagingAI.Web.Services.Interfaces;

namespace ImagingAI.Web.Services.Mock;

public sealed class MockFhirConnectionTester : IFhirConnectionTester
{
    public Task<FhirConnectionResult> TestAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new FhirConnectionResult(false, "Mock 模式未執行 FHIR 連線測試。"));
    }
}
