// <copyright file="Program.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;

// Inspect metadata only. Never load or execute plugin code in the installer.
using var stream = File.OpenRead(args[0]);
using var pe = new PEReader(stream);
var metadata = pe.GetMetadataReader();
var assembly = metadata.GetAssemblyDefinition();
var nameOnDisk = Path.GetFileNameWithoutExtension(args[0]);
if (metadata.GetString(assembly.Name) != nameOnDisk) return 1;

bool host = args.Length == 2 && args[1] == "--host";
bool checkReferences = args.Length == 2 && !host;
var references = new Dictionary<string, string>();
if (checkReferences)
{
    foreach (var handle in metadata.AssemblyReferences)
    {
        var reference = metadata.GetAssemblyReference(handle);
        var name = metadata.GetString(reference.Name);
        if (name is not ("GameHelper" or "GameOffsets" or "ClickableTransparentOverlay")) continue;
        var path = Path.Combine(args[1], name + ".dll");
        var installed = AssemblyName.GetAssemblyName(path);
        if (installed.Name != name || installed.Version != reference.Version)
        {
            Console.Error.WriteLine($"{nameOnDisk} requires {name} {reference.Version}; found {installed.FullName}.");
            return 1;
        }

        references.Add(name, reference.Version.ToString());
    }
}

var count = 0;
foreach (var handle in metadata.TypeDefinitions)
{
    var type = metadata.GetTypeDefinition(handle);
    if ((type.Attributes & TypeAttributes.Sealed) == 0 || type.BaseType.Kind != HandleKind.TypeSpecification) continue;
    var signature = metadata.GetBlobReader(metadata.GetTypeSpecification((TypeSpecificationHandle)type.BaseType).Signature);
    if (signature.ReadByte() != 0x15 || signature.ReadByte() != 0x12) continue;
    var coded = signature.ReadCompressedInteger();
    string name, space;
    if ((coded & 3) == 1)
    {
        var parent = metadata.GetTypeReference(MetadataTokens.TypeReferenceHandle(coded >> 2));
        if (checkReferences && (parent.ResolutionScope.Kind != HandleKind.AssemblyReference ||
            metadata.GetString(metadata.GetAssemblyReference((AssemblyReferenceHandle)parent.ResolutionScope).Name) != "GameHelper"))
            continue;
        name = metadata.GetString(parent.Name); space = metadata.GetString(parent.Namespace);
    }
    else if (!checkReferences && (coded & 3) == 0)
    {
        var parent = metadata.GetTypeDefinition(MetadataTokens.TypeDefinitionHandle(coded >> 2));
        name = metadata.GetString(parent.Name); space = metadata.GetString(parent.Namespace);
    }
    else continue;
    if (name == "PCore`1" && space == "GameHelper.Plugin") count++;
}
if (!host && count != 1)
{
    Console.Error.WriteLine($"Expected one sealed GameHelper plugin in {nameOnDisk}; found {count}.");
    return 1;
}

Console.WriteLine(JsonSerializer.Serialize(new
{
    name = nameOnDisk,
    version = assembly.Version.ToString(),
    mvid = metadata.GetGuid(metadata.GetModuleDefinition().Mvid),
    references,
}));
return 0;
