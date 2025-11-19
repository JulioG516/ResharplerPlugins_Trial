using System.Threading;
using JetBrains.Application.BuildScript.Application.Zones;
using JetBrains.ReSharper.Feature.Services;
using JetBrains.ReSharper.Psi.CSharp;
using JetBrains.ReSharper.TestFramework;
using JetBrains.TestFramework;
using JetBrains.TestFramework.Application.Zones;
using NUnit.Framework;

[assembly: Apartment(ApartmentState.STA)]

namespace ReSharperPlugin.ResharperPlugin.Tests
{
    [ZoneDefinition]
    public class ResharperPluginTestEnvironmentZone : ITestsEnvZone, IRequire<PsiFeatureTestZone>,
        IRequire<IResharperPluginZone>
    {
    }

    [ZoneMarker]
    public class ZoneMarker : IRequire<ICodeEditingZone>, IRequire<ILanguageCSharpZone>,
        IRequire<ResharperPluginTestEnvironmentZone>
    {
    }

    [SetUpFixture]
    public class ResharperPluginTestsAssembly : ExtensionTestEnvironmentAssembly<ResharperPluginTestEnvironmentZone>
    {
    }
}