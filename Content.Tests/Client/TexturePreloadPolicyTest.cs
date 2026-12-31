// c SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Client.SS220.Lighting;
using Moq;
using NUnit.Framework;
using Robust.Shared;
using Robust.Shared.Configuration;

namespace Content.Tests.Client;

[TestFixture]
public sealed class TexturePreloadPolicyTest
{
    [TestCase(false, 12288)]
    [TestCase(false, 4096)]
    [TestCase(true, 12288)]
    [TestCase(true, 4096)]
    [TestCase(true, 512)]
    [TestCase(true, -1)]
    public void StartupUsesLazyTexturesUnlessOptedIn(bool explicitPreload, int atlasSize)
    {
        var config = new Mock<IConfigurationManager>();
        config.Setup(c => c.GetCVar(CVars.ResTexturePreloadingEnabled)).Returns(explicitPreload);
        config.Setup(c => c.GetCVar(CVars.ResRSIAtlasSize)).Returns(atlasSize);

        TexturePreloadPolicy.Apply(config.Object);

        config.Verify(c => c.OverrideDefault(CVars.ResTexturePreloadingEnabled, false), Times.Once);
        config.Verify(c => c.OverrideDefault(CVars.ResRSIAtlasSize, 4096), Times.Once);
        config.Verify(c => c.SetCVar(CVars.ResTexturePreloadingEnabled, It.IsAny<bool>(), It.IsAny<bool>()), Times.Never);
        config.Verify(c => c.SetCVar(CVars.ResRSIAtlasSize, 4096, false),
            explicitPreload && atlasSize != 4096 ? Times.Once() : Times.Never());
    }
}
