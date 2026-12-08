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

    public static SchemaRegistry CreateMultiRoot() {
        var modDependency = new SchemaType {
                Name = "ModDependency",
                FullName = "Verse.ModDependency",
                Kind = SchemaTypeKind.Object
            }
            .WithField("packageId", SchemaType.String);

        var modMetaData = new SchemaType {
                Name = "ModMetaData",
                FullName = "Verse.ModMetaData",
                Kind = SchemaTypeKind.Object,
                Description = "RimWorld mod metadata (`About.xml`)."
            }
            .WithField("packageId", SchemaType.String)
            .WithField("author", SchemaType.String, defaultValue: "Anonymous")
            .WithField("steamAppId", SchemaType.Int, defaultValue: "0")
            .WithField("supportedVersions", SchemaType.ListOf(SchemaType.String))
            .WithField("modDependencies", SchemaType.ListOf(modDependency))
            .WithField("descriptionsByVersion", SchemaType.Opaque("VersionedData<String>"));

        var orderEnum = new SchemaType {
            Name = "Order",
            FullName = "Verse.PatchOperationAdd+Order",
            Kind = SchemaTypeKind.Enum,
            EnumValues = ["Append", "Prepend"]
        };

        var patchOp = new SchemaType {
            Name = "PatchOperation",
            FullName = "Verse.PatchOperation",
            Kind = SchemaTypeKind.Object,
            RequiresClassAttribute = true
        };

        var patchOpAdd = new SchemaType {
                Name = "PatchOperationAdd",
                FullName = "Verse.PatchOperationAdd",
                BaseTypeName = "PatchOperationPathed",
                AssemblyName = "Assembly-CSharp",
                Kind = SchemaTypeKind.Object
            }
            .WithField("xpath", SchemaType.String)
            .WithField("value", SchemaType.Opaque("XmlContainer"))
            .WithField("order", orderEnum, defaultValue: "Append");

        var patchOpSequence = new SchemaType {
                Name = "PatchOperationSequence",
                FullName = "Verse.PatchOperationSequence",
                BaseTypeName = "PatchOperation",
                AssemblyName = "Assembly-CSharp",
                Kind = SchemaTypeKind.Object
            }
            .WithField("operations", SchemaType.ListOf(patchOp));

        var patchOpConditional = new SchemaType {
                Name = "PatchOperationConditional",
                FullName = "Verse.PatchOperationConditional",
                BaseTypeName = "PatchOperationPathed",
                AssemblyName = "Assembly-CSharp",
                Kind = SchemaTypeKind.Object
            }
            .WithField("xpath", SchemaType.String)
            .WithField("match", patchOp);

        var patchTypes = new Dictionary<string, SchemaType>(StringComparer.OrdinalIgnoreCase) {
            ["PatchOperationAdd"] = patchOpAdd,
            ["PatchOperationSequence"] = patchOpSequence,
            ["PatchOperationConditional"] = patchOpConditional
        };

        SubclassCandidate[] patchSubclasses = [
            new("PatchOperationAdd", "PatchOperationPathed", "Assembly-CSharp", false),
            new("PatchOperationConditional", "PatchOperationPathed", "Assembly-CSharp", false),
            new("PatchOperationSequence", "PatchOperation", "Assembly-CSharp", false)
        ];

        var patchRoot = new SchemaType {
                Name = "Patch",
                Kind = SchemaTypeKind.Object,
                Description = "RimWorld XML patch root element.",
                AllowRepeatableChildren = true
            }
            .WithField("Operation", patchOp);

        var defsRoot = CreateMinimalDefs().RootType;

        return new SchemaRegistry(
                typeResolver: name => patchTypes.GetValueOrDefault(name),
                subclassResolver: baseName => baseName == "Verse.PatchOperation" ? patchSubclasses : []) {
                RootElementName = "Defs",
                RootType = defsRoot,
                IgnoreUnrecognizedRoots = true
            }
            .WithRoot("ModMetaData", modMetaData)
            .WithRoot("Patch", patchRoot);
    }
}