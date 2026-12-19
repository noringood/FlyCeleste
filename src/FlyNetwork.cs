using System;
using System.IO;

namespace FlyCeleste;

internal sealed class FlyNetwork {
    internal const int TerrainSensors = 18;
    internal const int PlatformSensors = 6;
    internal const int SpringSensors = 5;
    internal const int Sensors = TerrainSensors + PlatformSensors + SpringSensors;
    internal const int NeuronCount = 256;
    internal const int LegacyFeatures = 65;
    internal const int Features = NeuronCount + 1;
    private const int Stimulated = 96;
    private readonly int count;
    private readonly int[] source, target;
    private readonly float[] weight, voltage, current, incoming, stimulus;
    private readonly bool[] fired;
    private readonly bool[] firedDuringDecision;
    private readonly int[] refractory, outputs;
    private readonly float[,] encoder;
    internal int Neurons => count;
    internal int ReadoutNeurons => outputs.Length;
    internal int Connections => source.Length;
    internal int Spikes { get; private set; }
    internal int ActiveNeurons { get; private set; }

    internal FlyNetwork(Stream stream) {
        using var reader = new BinaryReader(stream);
        if (reader.ReadUInt32() != 0x31594C46)
            throw new InvalidDataException("Expected FlyWire graph FLY1.");
        count = reader.ReadInt32();
        int links = reader.ReadInt32();
        if (count != NeuronCount || links < 1 || links > count * count)
            throw new InvalidDataException("Invalid FlyWire graph dimensions.");
        for (int i = 0; i < count; i++)
            reader.ReadInt64(); // Original FlyWire root IDs, retained for attribution and provenance.
        source = new int[links]; target = new int[links]; weight = new float[links];
        var fanIn = new float[count];
        for (int i = 0; i < links; i++) {
            source[i] = reader.ReadUInt16();
            target[i] = reader.ReadUInt16();
            weight[i] = reader.ReadInt32();
            if (source[i] >= count || target[i] >= count || weight[i] == 0)
                throw new InvalidDataException("Invalid FlyWire connection.");
            fanIn[target[i]] += Math.Abs(weight[i]);
        }
        for (int i = 0; i < links; i++)
            weight[i] *= 0.275f / MathF.Max(1, MathF.Sqrt(fanIn[target[i]] / 40f));
        voltage = new float[count]; current = new float[count]; incoming = new float[count];
        refractory = new int[count]; fired = new bool[count]; stimulus = new float[count];
        firedDuringDecision = new bool[count];
        outputs = new int[Features - 1];
        var random = new Random(783);
        var permutation = new int[count];
        for (int i = 0; i < count; i++) permutation[i] = i;
        random.Shuffle(permutation);
        encoder = new float[count, Sensors + 1];
        var platformRandom = new Random(784);
        var springRandom = new Random(785);
        for (int i = 0; i < Stimulated; i++) {
            int neuron = permutation[i];
            encoder[neuron, Sensors] = 8 + random.NextSingle() * 10;
            for (int sensor = 0; sensor < TerrainSensors; sensor++)
                encoder[neuron, sensor] = (random.NextSingle() - 0.5f) * 8;
            for (int sensor = TerrainSensors; sensor < TerrainSensors + PlatformSensors; sensor++)
                encoder[neuron, sensor] = (platformRandom.NextSingle() - 0.5f) * 3;
            for (int sensor = TerrainSensors + PlatformSensors; sensor < Sensors; sensor++)
                encoder[neuron, sensor] = (springRandom.NextSingle() - 0.5f) * 3;
        }
        // The original 64 channels keep their positions so existing weights retain their meaning.
        for (int i = 0; i < outputs.Length; i++) outputs[i] = permutation[(i + Stimulated) % count];
    }

    internal void Reset() {
        Array.Clear(voltage); Array.Clear(current); Array.Clear(incoming);
        Array.Clear(fired); Array.Clear(refractory);
        Spikes = ActiveNeurons = 0;
    }

    // One motor decision reads spike counts and membrane voltage across the whole graph.
    internal float[] Encode(ReadOnlySpan<float> sensors) {
        var features = new float[Features];
        features[0] = 1;
        Spikes = ActiveNeurons = 0;
        Array.Clear(firedDuringDecision);
        for (int i = 0; i < count; i++) {
            float drive = encoder[i, Sensors];
            if (drive > 0)
                for (int k = 0; k < Sensors; k++) drive += encoder[i, k] * sensors[k];
            stimulus[i] = Math.Clamp(drive, 0, 32);
        }
        for (int tick = 0; tick < 24; tick++) {
            Array.Clear(incoming);
            for (int edge = 0; edge < source.Length; edge++)
                if (fired[source[edge]]) incoming[target[edge]] += weight[edge];
            for (int neuron = 0; neuron < count; neuron++) {
                current[neuron] = Math.Clamp(0.819f * current[neuron] + incoming[neuron], -40, 60);
                fired[neuron] = false;
                if (refractory[neuron] > 0) {
                    refractory[neuron]--;
                    continue;
                }
                voltage[neuron] += 0.049f * (current[neuron] + stimulus[neuron] - voltage[neuron]);
                if (voltage[neuron] < 7) continue;
                voltage[neuron] = 0;
                refractory[neuron] = 2;
                fired[neuron] = true;
                Spikes++;
                if (!firedDuringDecision[neuron]) {
                    firedDuringDecision[neuron] = true;
                    ActiveNeurons++;
                }
            }
            for (int i = 0; i < outputs.Length; i++)
                features[i + 1] += fired[outputs[i]] ? 1f : 0f;
        }
        for (int i = 0; i < outputs.Length; i++)
            features[i + 1] = Math.Clamp(features[i + 1] / 4 + voltage[outputs[i]] / 28, -1, 1);
        return features;
    }
}
