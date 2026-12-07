using System.Buffers.Binary;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace TrainerStudio.AppTests;

internal static class HelperSymbols
{
    internal static void AssertMatches(string dllPath, string pdbPath, IReadOnlyDictionary<string, string> sources)
    {
        using var image = File.OpenRead(dllPath);
        using var pe = new PEReader(image);
        using var symbols = File.OpenRead(pdbPath);
        using var provider = MetadataReaderProvider.FromPortablePdbStream(symbols);
        var reader = provider.GetMetadataReader();
        var id = reader.DebugMetadataHeader!.Id;
        var directory = Assert.Single(pe.ReadDebugDirectory().Where(item => item.Type == DebugDirectoryEntryType.CodeView));
        var codeView = pe.ReadCodeViewDebugDirectoryData(directory);
        Assert.Equal(new Guid(id.AsSpan(0, 16)), codeView.Guid);
        Assert.Equal(BinaryPrimitives.ReadUInt32LittleEndian(id.AsSpan(16, 4)), directory.Stamp);
        Assert.Equal(Path.GetFileName(pdbPath), codeView.Path);
        Assert.Equal(sources.Count, reader.Documents.Count);
        foreach (var handle in reader.Documents)
        {
            var document = reader.GetDocument(handle);
            string name = reader.GetString(document.Name);
            Assert.True(sources.TryGetValue(name, out string? source), "Unexpected PDB source: " + name);
            byte[] bytes = Encoding.UTF8.GetBytes(source!);
            var algorithm = reader.GetGuid(document.HashAlgorithm);
            byte[] hash = algorithm == new Guid("8829d00f-11b8-4213-878b-770e8597ac16") ? SHA256.HashData(bytes) : SHA1.HashData(bytes);
            Assert.Equal(hash, reader.GetBlobBytes(document.Hash));
            Assert.Contains(reader.GetCustomDebugInformation(handle), custom =>
                reader.GetGuid(reader.GetCustomDebugInformation(custom).Kind) == new Guid("0e8a571b-6926-466e-b4ad-8ab04611f5fe"));
        }
        Assert.Contains(reader.MethodDebugInformation, handle => reader.GetMethodDebugInformation(handle).GetSequencePoints().Any(point => !point.IsHidden));
    }
}
