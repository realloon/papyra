using Papyra.Server.Schema;

namespace Papyra.Tests;

internal static class TestSchemas {
    public static SchemaRegistry CreateMinimalDefs() {
        var graphicType = new SchemaType {
                Name = "GraphicData",
                Kind = SchemaTypeKind.Object
            }
            .WithField("texPath", SchemaType.String)
            .WithField("drawSize", SchemaType.Float, defaultValue: "1");

        var skillDef = new SchemaType {
                Name = "SkillDef",
                FullName = "RimWorld.SkillDef",
                Kind = SchemaTypeKind.Object,
                BaseTypeName = "Def"
            }
            .WithField("defName", SchemaType.String)
            .WithField("label", SchemaType.String);

        var thingDef = new SchemaType {
                Name = "ThingDef",
                FullName = "Verse.ThingDef",
                Kind = SchemaTypeKind.Object,
                BaseTypeName = "BuildableDef"
            }
            .WithField("defName", SchemaType.String)
            .WithField("label", SchemaType.String)
            .WithField("stackLimit", SchemaType.Int, defaultValue: "1")
            .WithField("useHitPoints", SchemaType.Bool, defaultValue: "true")
            .WithField("workSkill", SchemaType.DefRef("SkillDef", "RimWorld.SkillDef"))
            .WithField("recipeUsers", SchemaType.ListOf(SchemaType.DefRef("ThingDef", "Verse.ThingDef")))
            .WithField("graphicData", graphicType)
            .WithField("weaponTags", SchemaType.ListOf(SchemaType.String));

        var defsRoot = new SchemaType {
                Name = "Defs",
                Kind = SchemaTypeKind.Object,
                AllowRepeatableChildren = true
            }
            .WithField("ThingDef", thingDef)
            .WithField("SkillDef", skillDef);

        return new SchemaRegistry {
            RootElementName = "Defs",
            RootType = defsRoot
        };
    }
}