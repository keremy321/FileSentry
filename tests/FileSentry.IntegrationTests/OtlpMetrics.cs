using System.Buffers.Binary;
using System.Text;

namespace FileSentry.IntegrationTests;

// Reads the parts of an OTLP ExportMetricsServiceRequest that the tests check. The numbers are the
// field numbers of the protocol:
// https://github.com/open-telemetry/opentelemetry-proto/blob/main/opentelemetry/proto/metrics/v1/metrics.proto
internal sealed class OtlpMetrics
{
    public OtlpMetrics(byte[] request)
    {
        foreach (byte[] resourceMetrics in Messages(request, 1))
        {
            foreach (byte[] resource in Messages(resourceMetrics, 1))
            {
                ReadAttributes(resource, 1, Resource);
            }

            foreach (byte[] scopeMetrics in Messages(resourceMetrics, 2))
            {
                foreach (byte[] scope in Messages(scopeMetrics, 1))
                {
                    ReadAttributes(scope, 3, ScopeAttributes);
                }

                foreach (byte[] metric in Messages(scopeMetrics, 2))
                {
                    ReadMetric(metric);
                }
            }
        }
    }

    public Dictionary<string, string> Resource { get; } = [];

    public Dictionary<string, string> ScopeAttributes { get; } = [];

    public List<Point> Points { get; } = [];

    // Instrument is "Histogram", "Counter", "UpDownCounter", or "Gauge", as in docs/metrics.md. The value
    // of a histogram is its number of measurements.
    internal sealed record Point(
        string Name,
        string Unit,
        string Instrument,
        Dictionary<string, string> Attributes,
        double Value,
        bool HasExemplar);

    private void ReadMetric(byte[] metric)
    {
        string name = Encoding.UTF8.GetString(Messages(metric, 1).Single());
        string unit = Encoding.UTF8.GetString(Messages(metric, 3).SingleOrDefault() ?? []);
        AddPoints(Messages(metric, 5), _ => "Gauge", attributes: 7, exemplars: 5);
        AddPoints(
            Messages(metric, 7),
            sum => Fields(sum).Any(field => field is { Number: 3, Value: 1 }) ? "Counter" : "UpDownCounter",
            attributes: 7,
            exemplars: 5);
        AddPoints(Messages(metric, 9), _ => "Histogram", attributes: 9, exemplars: 8);

        void AddPoints(
            IEnumerable<byte[]> data, Func<byte[], string> getInstrument, int attributes, int exemplars)
        {
            foreach (byte[] item in data)
            {
                foreach (byte[] point in Messages(item, 1))
                {
                    var values = new Dictionary<string, string>();
                    ReadAttributes(point, attributes, values);
                    Points.Add(new Point(
                        name,
                        unit,
                        getInstrument(item),
                        values,
                        ReadValue(point, isHistogram: attributes == 9),
                        Messages(point, exemplars).Any()));
                }
            }
        }
    }

    // Field 4 is the count of a histogram. Otherwise it is a number as a double, and field 6 one as an integer.
    private static double ReadValue(byte[] point, bool isHistogram)
    {
        (int number, ulong value, byte[] _) = Fields(point)
            .Single(field => field.Number == 4 || (field.Number == 6 && !isHistogram));
        return number == 6 || isHistogram ? (long)value : BitConverter.UInt64BitsToDouble(value);
    }

    private static void ReadAttributes(byte[] message, int field, Dictionary<string, string> target)
    {
        foreach (byte[] attribute in Messages(message, field))
        {
            (int number, ulong value, byte[] bytes) = Fields(Messages(attribute, 2).Single()).Single();
            target[Encoding.UTF8.GetString(Messages(attribute, 1).Single())] =
                number == 1 ? Encoding.UTF8.GetString(bytes) : value.ToString();
        }
    }

    private static IEnumerable<byte[]> Messages(byte[] message, int number) =>
        Fields(message).Where(field => field.Number == number).Select(field => field.Bytes);

    private static List<(int Number, ulong Value, byte[] Bytes)> Fields(byte[] message)
    {
        var fields = new List<(int, ulong, byte[])>();
        int position = 0;
        while (position < message.Length)
        {
            ulong tag = ReadVarint();
            int number = (int)(tag >> 3);
            switch (tag & 7)
            {
                case 0:
                    fields.Add((number, ReadVarint(), []));
                    break;
                case 1:
                    fields.Add((number, BinaryPrimitives.ReadUInt64LittleEndian(Read(8)), []));
                    break;
                case 2:
                    fields.Add((number, 0, Read((int)ReadVarint())));
                    break;
                case 5:
                    fields.Add((number, BinaryPrimitives.ReadUInt32LittleEndian(Read(4)), []));
                    break;
                default:
                    throw new InvalidDataException("Unexpected protobuf wire type.");
            }
        }

        return fields;

        byte[] Read(int length)
        {
            position += length;
            return message[(position - length)..position];
        }

        ulong ReadVarint()
        {
            ulong value = 0;
            for (int shift = 0; ; shift += 7)
            {
                byte next = message[position++];
                value |= (ulong)(next & 0x7F) << shift;
                if (next < 0x80)
                {
                    return value;
                }
            }
        }
    }
}
