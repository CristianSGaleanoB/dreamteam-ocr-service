using System.Reflection;

namespace OcrService.Architecture.Tests;

public sealed class ProviderBoundaryTests
{
    [Theory]
    [InlineData("OcrService.Domain")]
    [InlineData("OcrService.Application")]
    public void ProviderContractsInInnerLayersNeverReferenceAzureSdkTypes(string name)
    {
        var assembly = Assembly.Load(name);
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference =>
            reference.Name!.StartsWith("Azure.", StringComparison.Ordinal) || reference.Name == "System.ClientModel");
    }

    [Fact]
    public void CloudComponentsDoNotReceiveLocalRecognitionOrLocalEngineConfiguration()
    {
        var assembly = Assembly.Load("OcrService.Infrastructure");
        var cloudTypes = assembly.GetTypes().Where(t => t.Namespace == "OcrService.Infrastructure.Engines.AzureDocumentIntelligence").ToArray();
        Assert.NotEmpty(cloudTypes);
        var forbidden = new[] { "MultiformatEngine", "OcrMyPdfEngine", "IOcrEngine", "IOcrProcessor", "EngineOptions", "MultiformatOptions" };
        Assert.DoesNotContain(cloudTypes.SelectMany(t => t.GetConstructors()).SelectMany(c => c.GetParameters()),
            parameter => forbidden.Contains(parameter.ParameterType.Name, StringComparer.Ordinal));
        Assert.DoesNotContain(cloudTypes.SelectMany(t => t.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)),
            field => forbidden.Contains(field.FieldType.Name, StringComparer.Ordinal));
    }
}
