using System.Buffers;
using ExtenderApp.Serialization.Abstractions;
using ExtenderApp.Serialization.Contracts;

namespace ExtenderApp.Serialization.Formatters
{
    internal interface IBoundedLegacyFormatter<T>
    {
        T DeserializeSingle(ref SpanReader<byte> reader);
    }

    /// <summary>
    /// 静态可空格式化器类，用于处理可空的结构体类型的序列化和反序列化。
    /// </summary>
    /// <typeparam name="T">结构体类型</typeparam>
    public sealed class NullableFormatter<T> : ResolverFormatter<T?>, IBoundedLegacyFormatter<T?>
        where T : struct
    {
        /// <summary>
        /// 底层格式化器，用于处理非可空结构体类型的序列化和反序列化。
        /// </summary>
        private readonly BinaryFormatter<T> _formatter;

        public NullableFormatter(BinaryFormatterResolver resolver) : base(resolver)
        {
            _formatter = GetFormatter<T>();
        }

        public override sealed void Serialize(ref SpanWriter<byte> writer, T? value)
        {
            if (value.HasValue)
            {
                _formatter.Serialize(ref writer, value.Value);
            }
            else
            {
                WriteNil(ref writer);
            }
        }

        public override sealed void Serialize(IBufferWriter<byte> writer, T? value)
        {
            if (value.HasValue)
            {
                _formatter.Serialize(writer, value.Value);
            }
            else
            {
                WriteNil(writer);
            }
        }

        public override sealed T? Deserialize(ref SequenceReader<byte> reader)
        {
            if (!reader.TryPeek(out byte marker)) throw new EndOfStreamException();
            RejectAmbiguousGuidMarker(marker);
            if (TryReadNil(ref reader))
            {
                return null;
            }
            return _formatter.Deserialize(ref reader);
        }

        public override sealed T? Deserialize(ref SpanReader<byte> reader)
        {
            if (!reader.TryPeek(out byte marker)) throw new EndOfStreamException();
            RejectAmbiguousGuidMarker(marker);
            if (TryReadNil(ref reader))
            {
                return null;
            }
            return _formatter.Deserialize(ref reader);
        }

        T? IBoundedLegacyFormatter<T?>.DeserializeSingle(ref SpanReader<byte> reader)
        {
            if (_formatter is not GuidFormatter || !reader.TryPeek(out byte marker) || marker != BinaryOptions.Nil)
                return Deserialize(ref reader);

            if (reader.Remaining == 1)
            {
                reader.Advance(1);
                return null;
            }
            if (reader.Remaining == _formatter.DefaultLength)
                return _formatter.Deserialize(ref reader);
            throw new InvalidDataException("A single Legacy Nullable<Guid> must be one or sixteen bytes.");
        }

        private void RejectAmbiguousGuidMarker(byte marker)
        {
            // The legacy wire format uses the same byte for null and the first byte of some raw Guids.
            if (_formatter is GuidFormatter && marker == BinaryOptions.Nil)
                throw new InvalidDataException("Ambiguous Legacy Nullable<Guid>; use a bounded single-value read.");
        }

        public override sealed long GetLength(T? value)
        {
            return value.HasValue ? _formatter.GetLength(value.Value) : 1;
        }
    }
}
