namespace Awc.Plugin.Lotus.Textures.Dds;

public enum LotusTextureKind : uint
{
    DiffuseEmissionTint = 0xA3,
    BillboardSpritemapDiffuse = 0xA4,
    BillboardSpritemapNormal = 0xA5,
    Roughness = 0xA7,
    Skybox = 0xAB,
    Texture174 = 0xAE,
    Texture176 = 0xB0,
    Cubemap = 0xB1,
    NormalMap = 0xB8,
    Packmap = 0xBC,
    Texture194 = 0xC2,
    DetailsPack = 0xC3,
}

public static class LotusTextureKindExtensions
{
    public static bool IsSupported(uint fileType) =>
        Enum.IsDefined(typeof(LotusTextureKind), fileType);
}
