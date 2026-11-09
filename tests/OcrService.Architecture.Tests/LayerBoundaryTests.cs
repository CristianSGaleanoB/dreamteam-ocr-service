using System.Reflection;

namespace OcrService.Architecture.Tests;

public sealed class LayerBoundaryTests
{
    [Theory]
    [InlineData("OcrService.Domain")]
    [InlineData("OcrService.Application")]
    public void InnerLayersNeverReferenceHostsInfrastructureOrLegacyModels(string name)
    {
        var assembly = Assembly.Load(name);
        var dependencies = assembly.GetReferencedAssemblies().Select(reference => reference.Name!).ToArray();
        Assert.DoesNotContain(dependencies, value => value.StartsWith("OcrService.Infrastructure", StringComparison.Ordinal)
            || value.StartsWith("OcrService.Api", StringComparison.Ordinal)
            || value.StartsWith("PaperlessAcl.Ocr", StringComparison.Ordinal)
            || value.StartsWith("PaperlessAcl.Service", StringComparison.Ordinal));
        Assert.DoesNotContain(assembly.GetTypes(), type => type.FullName!.Contains("documents.models", StringComparison.OrdinalIgnoreCase));
    }
}
