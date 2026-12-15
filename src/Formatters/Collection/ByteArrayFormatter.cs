using System.Buffers;
using ExtenderApp.Serialization.Abstractions;
using ExtenderApp.Serialization.Contracts;

namespace ExtenderApp.Serialization.Formatters.Collection
{
    internal sealed class ByteArrayFormatter : ResolverFormatter<byte[]>
    {
        private readonly BinaryFormatter<int> _int;

        public ByteArrayFormatter(BinaryFormatterResolver resolver) : base(resolver)
        {
            _int = GetFormatter<int>();
        }

        public override sealed byte[] Deserialize(ref SequenceReader<byte> reader)
        {
            if (reader.End) throw new EndOfStreamException();
            if (TryReadNil(ref reader))
            {
                return Array.Empty<byte>();
            }

            if (!TryReadArrayHeader(ref reader))
            {
                throw new InvalidDataException("无法反序列化数据，数据类型不匹配。");
            }

            var len = _int.Deserialize(ref reader);
            if (len == 0)
            {
                return Array.Empty<byte>();
            }

            if (len < 0) throw new InvalidDataException();
            if (len > reader.Remaining) throw new EndOfStreamException();
            byte[] array = new byte[len];
            if (!reader.TryRead(array)) throw new EndOfStreamException();
            return array;
        }

        public override sealed byte[] Deserialize(ref SpanReader<byte> reader)
        {
            if (reader.IsCompleted) throw new EndOfStreamException();
            if (TryReadNil(ref reader))
            {
                return Array.Empty<byte>();
            }

            if (!TryReadArrayHeader(ref reader))
            {
                throw new InvalidDataException("无法反序列化数据，数据类型不匹配。");
            }

            var len = _int.Deserialize(ref reader);
            if (len == 0)
            {
                return Array.Empty<byte>();
            }

            if (len < 0) throw new InvalidDataException();
            if (len > reader.Remaining) throw new EndOfStreamException();
            byte[] array = new byte[len];
            if (!reader.TryRead(array)) throw new EndOfStreamException();
            return array;
        }

        public override sealed void Serialize(IBufferWriter<byte> writer, byte[] value)
        {
            if (value == null || value == Array.Empty<byte>())
            {
                WriteNil(writer);
                return;
            }

            WriteArrayHeader(writer);
            _int.Serialize(writer, value.Length);
            writer.Write(value);
        }

        public override sealed void Serialize(ref SpanWriter<byte> writer, byte[] value)
        {
            if (value == null || value == Array.Empty<byte>())
            {
                WriteNil(ref writer);
                return;
            }

            WriteArrayHeader(ref writer);
            _int.Serialize(ref writer, value.Length);
            writer.Write(value);
        }

        public override sealed long GetLength(byte[] value)
        {
            if (value == null || value == Array.Empty<byte>())
            {
                return NilLength;
            }

            long result = 1 + _int.GetLength(value.Length);
            result += value.Length;
            return result;
        }
    }
}
