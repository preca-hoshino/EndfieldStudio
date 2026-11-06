using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Text;

namespace AnimeStudio
{
    /// <summary>Reads bounded TypeTree data, resolving Unity version-2 managed reference payloads.</summary>
    public static class ManagedReferenceTypeTreeReader
    {
        private const int MaxBytes = 64 * 1024 * 1024;
        private const int MaxElements = 1_000_000;
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);

        public static OrderedDictionary Read(Object source)
        {
            if (source.byteSize > MaxBytes) throw new InvalidDataException("TypeTree object exceeds the 64 MiB read limit");
            return Read(source.GetRawData(), source.serializedType?.m_Type, source.assetsFile.m_RefTypes ?? new(), source.reader.Endian);
        }

        public static OrderedDictionary Read(byte[] data, TypeTree tree, IEnumerable<SerializedType> referenceTypes,
            EndianType endian = EndianType.LittleEndian)
        {
            if (data.Length > MaxBytes) throw new InvalidDataException("TypeTree object exceeds the 64 MiB read limit");
            using var stream = new MemoryStream(data, false);
            using var reader = new EndianBinaryReader(stream, endian);
            var context = new Context(reader, referenceTypes);
            var result = context.Value(Build(tree), null, false, 0) as OrderedDictionary
                ?? throw new InvalidDataException("TypeTree root must be an object");
            if (reader.Position != reader.Length)
                throw new InvalidDataException($"TypeTree consumed {reader.Position} of {reader.Length} bytes");
            return result;
        }

        private sealed record Node(TypeTreeNode Info, List<Node> Children);

        private static Node Build(TypeTree tree)
        {
            if (tree?.m_Nodes == null || tree.m_Nodes.Count == 0) throw new InvalidDataException("Missing TypeTree schema");
            var stack = new Stack<Node>();
            Node root = null;
            foreach (var item in tree.m_Nodes)
            {
                var node = new Node(item, new());
                while (stack.Count > 0 && stack.Peek().Info.m_Level >= item.m_Level) stack.Pop();
                if (stack.Count == 0)
                {
                    if (root != null) throw new InvalidDataException("TypeTree has multiple roots");
                    root = node;
                }
                else stack.Peek().Children.Add(node);
                stack.Push(node);
            }
            return root;
        }

        private sealed class Context
        {
            private readonly EndianBinaryReader reader;
            private readonly Dictionary<(string, string, string), Node> types = new();
            private int visited;

            public Context(EndianBinaryReader reader, IEnumerable<SerializedType> references)
            {
                this.reader = reader;
                foreach (var type in references)
                    if (!types.TryAdd((type.m_KlassName, type.m_NameSpace, type.m_AsmName), Build(type.m_Type)))
                        throw new InvalidDataException("Duplicate managed reference TypeTree schema");
            }

            private void Require(long count)
            {
                if (count < 0 || count > reader.Remaining) throw new InvalidDataException("Truncated TypeTree data");
            }

            private void Align()
            {
                long padding = (4 - reader.Position % 4) % 4;
                Require(padding);
                reader.Position += padding;
            }

            private int Count()
            {
                Require(4);
                int count = reader.ReadInt32();
                if (count < 0 || count > MaxElements) throw new InvalidDataException("Invalid TypeTree array/string length");
                return count;
            }

            private byte[] Bytes(int count)
            {
                Require(count);
                return reader.ReadBytes(count);
            }

            public object Value(Node node, OrderedDictionary parent, bool managedPayload, int depth)
            {
                if (depth > 128 || ++visited > 10_000_000) throw new InvalidDataException("TypeTree nesting/element read limit exceeded");
                var info = node.Info;
                object value;
                switch (info.m_Type)
                {
                    case "SInt8": Require(1); value = reader.ReadSByte(); break;
                    case "UInt8": case "char": Require(1); value = reader.ReadByte(); break;
                    case "short": case "SInt16": Require(2); value = reader.ReadInt16(); break;
                    case "UInt16": case "unsigned short": Require(2); value = reader.ReadUInt16(); break;
                    case "int": case "SInt32": Require(4); value = reader.ReadInt32(); break;
                    case "UInt32": case "unsigned int": case "Type*": Require(4); value = reader.ReadUInt32(); break;
                    case "long long": case "SInt64": Require(8); value = reader.ReadInt64(); break;
                    case "UInt64": case "unsigned long long": case "FileSize": Require(8); value = reader.ReadUInt64(); break;
                    case "float": Require(4); value = reader.ReadSingle(); break;
                    case "double": Require(8); value = reader.ReadDouble(); break;
                    case "bool": Require(1); value = reader.ReadBoolean(); break;
                    case "string":
                        try { value = StrictUtf8.GetString(Bytes(Count())); }
                        catch (DecoderFallbackException exception) { throw new InvalidDataException("Invalid TypeTree UTF-8 string", exception); }
                        Align();
                        break;
                    case "TypelessData": value = Bytes(Count()); break;
                    case "ReferencedObjectData":
                        if (parent?["type"] is not OrderedDictionary type)
                            throw new InvalidDataException("Managed reference data lacks its serialized type identity");
                        var key = ((string)type["class"], (string)type["ns"], (string)type["asm"]);
                        if (key == ("", "", "") && parent["rid"] is long id && id < 0) value = null;
                        else if (types.TryGetValue(key, out var schema)) value = Value(schema, null, true, depth + 1);
                        else throw new InvalidDataException($"Missing managed reference schema: {key}");
                        break;
                    default:
                        var array = info.m_Type == "Array" ? node : node.Children.FirstOrDefault(child => child.Info.m_Type == "Array");
                        if (array != null)
                        {
                            if (array.Children.Count != 2 || array.Children[0].Info.m_Name != "size")
                                throw new InvalidDataException("Invalid TypeTree array schema");
                            int count = Count();
                            var element = array.Children[1];
                            if (element.Info.m_ByteSize > 0) Require((long)count * element.Info.m_ByteSize);
                            var elements = new object[count];
                            for (int index = 0; index < count; index++) elements[index] = Value(element, null, managedPayload, depth + 1);
                            value = elements;
                            if ((array.Info.m_MetaFlag & 0x4000) != 0) Align();
                        }
                        else if (node.Children.Count == 0 && info.m_ByteSize > 0) value = Bytes(info.m_ByteSize);
                        else
                        {
                            var fields = new OrderedDictionary();
                            foreach (var child in node.Children)
                            {
                                // Managed payload schemas include a synthetic registry
                                // node. Its references belong to the containing object's
                                // one registry and are not repeated in each payload.
                                if (managedPayload && child.Info.m_Type == "ManagedReferencesRegistry") continue;
                                if (fields.Contains(child.Info.m_Name)) throw new InvalidDataException("Duplicate TypeTree field name");
                                fields[child.Info.m_Name] = Value(child, fields, managedPayload, depth + 1);
                            }
                            if (info.m_Type == "ManagedReferencesRegistry")
                            {
                                if (fields["version"] is not int version || version != 2)
                                    throw new InvalidDataException("Unsupported managed reference registry version");
                                var ids = new HashSet<long>();
                                foreach (OrderedDictionary entry in (object[])fields["RefIds"])
                                    if (!ids.Add((long)entry["rid"])) throw new InvalidDataException("Duplicate managed reference ID");
                            }
                            value = fields;
                        }
                        break;
                }
                if ((info.m_MetaFlag & 0x4000) != 0) Align();
                return value;
            }
        }
    }
}
