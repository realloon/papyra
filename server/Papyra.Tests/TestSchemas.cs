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

        var thingDef = new SchemaType {
                Name = "ThingDef",
                Kind = SchemaTypeKind.Object,
                BaseTypeName = "BuildableDef"
            }
            .WithField("defName", SchemaType.String)
            .WithField("label", SchemaType.String)
            .WithField("stackLimit", SchemaType.Int, defaultValue: "1")
            .WithField("useHitPoints", SchemaType.Bool, defaultValue: "true")
            .WithField("graphicData", graphicType)
            .WithField("weaponTags", SchemaType.ListOf(SchemaType.String));

        var defsRoot = new SchemaType {
                Name = "Defs",
                Kind = SchemaTypeKind.Object,
                AllowRepeatableChildren = true
            }
            .WithField("ThingDef", thingDef);

        return new SchemaRegistry {
            RootElementName = "Defs",
            RootType = defsRoot
        };
    }
}