/*
DS4Windows
Copyright (C) 2023  Travis Nickles

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.
*/

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DS4Windows.DS4Control
{
    public class AudioHapticsSettings
    {
        public bool Enabled { get; set; } = false;
        // 0 = Mix (keep classic rumble), 1 = Replace (suppress classic DualSense rumble)
        public int Mode { get; set; } = 0;
        // Empty = Default Windows Playback Device, otherwise active WASAPI render FriendlyName
        public string SourceDeviceName { get; set; } = string.Empty;
        public int GainPercent { get; set; } = 100;
        // 0 = 80 Hz (Deep), 1 = 160 Hz (Balanced), 2 = 240 Hz (Punchy), 3 = 400 Hz (Wide)
        public int BassFocus { get; set; } = 1;
        // 0 = Subtle, 1 = Dynamic (Balanced), 2 = Aggressive (Strong)
        public int Response { get; set; } = 1;
        // 0 = Slow Ramp, 1 = Medium Ramp (Balanced), 2 = Fast Ramp, 3 = Instant Ramp
        public int Attack { get; set; } = 1;
        // 0 = Fast Fade, 1 = Medium Fade (Balanced), 2 = Slow Fade, 3 = Long Fade
        public int Release { get; set; } = 1;

        public void Reset()
        {
            Enabled = false;
            Mode = 0;
            SourceDeviceName = string.Empty;
            GainPercent = 100;
            BassFocus = 1;
            Response = 1;
            Attack = 1;
            Release = 1;
        }

        public void CopyFrom(AudioHapticsSettings other)
        {
            if (other == null)
            {
                Reset();
                return;
            }

            Enabled = other.Enabled;
            Mode = Math.Clamp(other.Mode, 0, 1);
            SourceDeviceName = other.SourceDeviceName ?? string.Empty;
            GainPercent = Math.Clamp(other.GainPercent, 0, 200);
            BassFocus = Math.Clamp(other.BassFocus, 0, 3);
            Response = Math.Clamp(other.Response, 0, 2);
            Attack = Math.Clamp(other.Attack, 0, 3);
            Release = Math.Clamp(other.Release, 0, 3);
        }
    }

    /// <summary>
    /// Audio-reactive HD Haptics engine ported from DS5 Bridge (AudioHelper --haptics-only).
    /// Captures Windows default render audio via WASAPI loopback, applies bass-focused DSP,
    /// and outputs stereo haptic waveforms to channels 3 & 4 of a 4-channel DualSense / DS5 Bridge
    /// WASAPI endpoint without touching the controller polling thread.
    /// </summary>
    public sealed class AudioHapticsEngine : IDisposable
    {
        private const int TargetSampleRate = 48000;
        private const int PicoInputBlockFrames = 512;
        private const float HapticsGateThreshold = 0.003f;
        private const float HapticsEnvelopeAttackDefault = 0.40f;
        private const float HapticsEnvelopeReleaseDefault = 0.025f;
        private const float HapticsGateOpenRate = 0.035f;
        private const float HapticsGateCloseRate = 0.004f;
        private const float HapticsOutputRampStep = 0.004f;

        private static readonly string[] BridgeEndpointAliases = new[]
        {
            "DS5 Bridge",
            "DualSense Edge Wireless Controller",
            "DualSense Wireless Controller",
            "Wireless Controller"
        };

        private readonly object stateLock = new object();
        private WasapiLoopbackCapture capture;
        private WasapiOut output;
        private BufferedWaveProvider outputBuffer;
        private WaveFormat outputFormat;
        private MMDevice captureDevice;
        private MMDevice targetDevice;
        private byte[] scratchBuffer = Array.Empty<byte>();
        private int scratchLength;
        private double resampleCredit;

        private bool isRunning;
        private bool desiredRunning;
        private int restartScheduled;
        private string desiredSourceDeviceName = string.Empty;

        // Live DSP parameters (updated lock-free via Volatile)
        private int gainPercent = 100;
        private int bassFocus = 1;
        private int response = 1;
        private int attack = 1;
        private int release = 1;

        // DSP filter/envelope state (accessed exclusively on capture callback thread)
        private float filterLeft;
        private float filterRight;
        private float envelopeLeft;
        private float envelopeRight;
        private float gate;
        private float outputRamp;

        public bool IsRunning
        {
            get { lock (stateLock) return isRunning; }
        }

        public string ActiveTargetName { get; private set; } = string.Empty;

        public void ApplySettings(AudioHapticsSettings settings)
        {
            if (settings == null || !settings.Enabled)
            {
                Stop();
                return;
            }

            UpdateLiveParameters(settings);
            string requestedSource = (settings.SourceDeviceName ?? string.Empty).Trim();

            lock (stateLock)
            {
                bool sourceChanged = !string.Equals(desiredSourceDeviceName, requestedSource, StringComparison.OrdinalIgnoreCase);
                desiredSourceDeviceName = requestedSource;
                desiredRunning = true;

                if (isRunning)
                {
                    if (!sourceChanged)
                    {
                        return;
                    }

                    StopInternalLocked();
                }
            }

            StartInternal();
        }

        public void UpdateLiveParameters(AudioHapticsSettings settings)
        {
            if (settings == null) return;

            Volatile.Write(ref gainPercent, Math.Clamp(settings.GainPercent, 0, 200));
            Volatile.Write(ref bassFocus, Math.Clamp(settings.BassFocus, 0, 3));
            Volatile.Write(ref response, Math.Clamp(settings.Response, 0, 2));
            Volatile.Write(ref attack, Math.Clamp(settings.Attack, 0, 3));
            Volatile.Write(ref release, Math.Clamp(settings.Release, 0, 3));
        }

        public void Stop()
        {
            lock (stateLock)
            {
                desiredRunning = false;
                StopInternalLocked();
            }
        }

        public void Dispose()
        {
            Stop();
        }

        public static List<string> ListRenderEndpointNames()
        {
            var names = new List<string>();
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                MMDevice[] devices = enumerator
                    .EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                    .ToArray();

                foreach (MMDevice dev in devices)
                {
                    try
                    {
                        string friendly = dev.FriendlyName?.Trim();
                        if (!string.IsNullOrEmpty(friendly) &&
                            !names.Contains(friendly, StringComparer.OrdinalIgnoreCase))
                        {
                            names.Add(friendly);
                        }
                    }
                    catch { }
                    finally
                    {
                        try { dev.Dispose(); } catch { }
                    }
                }
            }
            catch { }

            names.Sort(StringComparer.OrdinalIgnoreCase);
            return names;
        }

        public static string ProbeTargetEndpointStatus()
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                using var device = FindDualSense4ChEndpoint(enumerator);
                if (device == null)
                {
                    return "No 4-channel DualSense / DS5 Bridge audio device found";
                }

                var fmt = device.AudioClient.MixFormat;
                return $"Detected: {device.FriendlyName} ({fmt.Channels} ch, {fmt.SampleRate} Hz)";
            }
            catch (Exception ex)
            {
                return $"Audio probe error: {ex.Message}";
            }
        }

        public static Task<string> PlayTestPulseAsync(int testGainPercent)
        {
            return Task.Run(() =>
            {
                try
                {
                    using var enumerator = new MMDeviceEnumerator();
                    using var device = FindDualSense4ChEndpoint(enumerator);
                    if (device == null)
                    {
                        return "No 4-channel DualSense / DS5 Bridge audio device found.";
                    }

                    WaveFormat format = device.AudioClient.MixFormat;
                    if (format.Channels < 4)
                    {
                        return $"Endpoint '{device.FriendlyName}' only exposes {format.Channels} channel(s) (4 required).";
                    }

                    byte[] pcm = BuildTestPulsePcm(format, testGainPercent);
                    var provider = new BufferedWaveProvider(format)
                    {
                        BufferDuration = TimeSpan.FromSeconds(1),
                        DiscardOnBufferOverflow = false,
                        ReadFully = true
                    };
                    using var testOut = new WasapiOut(device, AudioClientShareMode.Shared, false, 60);
                    provider.AddSamples(pcm, 0, pcm.Length);
                    testOut.Init(provider);
                    testOut.Play();

                    int frameCount = pcm.Length / Math.Max(1, format.BlockAlign);
                    int durationMs = (int)Math.Ceiling((frameCount / (double)format.SampleRate) * 1000.0) + 120;
                    Thread.Sleep(Math.Clamp(durationMs, 150, 1500));
                    testOut.Stop();

                    return $"Test pulse played on '{device.FriendlyName}'.";
                }
                catch (Exception ex)
                {
                    return $"Test haptics failed: {ex.Message}";
                }
            });
        }

        private void StartInternal()
        {
            lock (stateLock)
            {
                if (!desiredRunning || isRunning)
                {
                    return;
                }

                try
                {
                    using var enumerator = new MMDeviceEnumerator();
                    MMDevice target = FindDualSense4ChEndpoint(enumerator);
                    if (target == null)
                    {
                        AppLogger.LogToGui("Audio Haptics: no active 4-channel DualSense / DS5 Bridge audio endpoint found.", true);
                        return;
                    }

                    MMDevice source = FindSourceRenderEndpoint(enumerator, desiredSourceDeviceName);
                    WaveFormat targetFmt = target.AudioClient.MixFormat;
                    if (targetFmt.Channels < 4)
                    {
                        string targetName = target.FriendlyName;
                        target.Dispose();
                        source.Dispose();
                        AppLogger.LogToGui($"Audio Haptics: endpoint '{targetName}' has only {targetFmt.Channels} channel(s).", true);
                        return;
                    }

                    ResetDspState();
                    outputFormat = targetFmt;
                    scratchBuffer = new byte[Math.Max(targetFmt.BlockAlign, targetFmt.BlockAlign * PicoInputBlockFrames)];
                    scratchLength = 0;
                    resampleCredit = 0;

                    outputBuffer = new BufferedWaveProvider(targetFmt)
                    {
                        BufferDuration = TimeSpan.FromMilliseconds(40),
                        DiscardOnBufferOverflow = true,
                        ReadFully = true
                    };

                    try
                    {
                        output = new WasapiOut(target, AudioClientShareMode.Shared, true, 10);
                        output.Init(outputBuffer);
                    }
                    catch
                    {
                        try { output?.Dispose(); } catch { }
                        output = new WasapiOut(target, AudioClientShareMode.Shared, false, 15);
                        output.Init(outputBuffer);
                    }
                    output.PlaybackStopped += OnStreamStoppedUnexpectedly;
                    output.Play();

                    capture = new WasapiLoopbackCapture(source);
                    capture.DataAvailable += OnCaptureDataAvailable;
                    capture.RecordingStopped += OnStreamStoppedUnexpectedly;
                    capture.StartRecording();

                    targetDevice = target;
                    captureDevice = source;
                    ActiveTargetName = target.FriendlyName;
                    isRunning = true;

                    AppLogger.LogToGui($"Audio Haptics started: '{source.FriendlyName}' -> '{target.FriendlyName}' (ch 3-4, {targetFmt.SampleRate} Hz)", false);
                }
                catch (Exception ex)
                {
                    AppLogger.LogToGui($"Audio Haptics failed to start: {ex.Message}", true);
                    StopInternalLocked();
                }
            }
        }

        private void StopInternalLocked()
        {
            bool wasRunning = isRunning;
            isRunning = false;
            ActiveTargetName = string.Empty;

            if (capture != null)
            {
                try
                {
                    capture.DataAvailable -= OnCaptureDataAvailable;
                    capture.RecordingStopped -= OnStreamStoppedUnexpectedly;
                    capture.StopRecording();
                }
                catch { }

                try { capture.Dispose(); } catch { }
                capture = null;
            }

            if (output != null)
            {
                try
                {
                    output.PlaybackStopped -= OnStreamStoppedUnexpectedly;
                    output.Stop();
                }
                catch { }

                try { output.Dispose(); } catch { }
                output = null;
            }

            outputBuffer = null;
            outputFormat = null;
            scratchBuffer = Array.Empty<byte>();
            scratchLength = 0;

            if (captureDevice != null)
            {
                try { captureDevice.Dispose(); } catch { }
                captureDevice = null;
            }

            if (targetDevice != null)
            {
                try { targetDevice.Dispose(); } catch { }
                targetDevice = null;
            }

            if (wasRunning)
            {
                AppLogger.LogToGui("Audio Haptics stopped.", false);
            }
        }

        private void OnStreamStoppedUnexpectedly(object sender, StoppedEventArgs e)
        {
            bool shouldRecover;
            lock (stateLock)
            {
                shouldRecover = desiredRunning && isRunning;
                if (shouldRecover)
                {
                    StopInternalLocked();
                }
            }

            if (shouldRecover && Interlocked.CompareExchange(ref restartScheduled, 1, 0) == 0)
            {
                Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(1500);
                        StartInternal();
                    }
                    finally
                    {
                        Interlocked.Exchange(ref restartScheduled, 0);
                    }
                });
            }
        }

        private void ResetDspState()
        {
            filterLeft = 0;
            filterRight = 0;
            envelopeLeft = 0;
            envelopeRight = 0;
            gate = 0;
            outputRamp = 0;
        }

        private void OnCaptureDataAvailable(object sender, WaveInEventArgs e)
        {
            if (!isRunning || e.BytesRecorded <= 0)
            {
                return;
            }

            WaveFormat inFormat = capture?.WaveFormat;
            WaveFormat outFormat = outputFormat;
            BufferedWaveProvider provider = outputBuffer;
            if (inFormat == null || outFormat == null || provider == null)
            {
                return;
            }

            int channels = Math.Max(1, inFormat.Channels);
            int bytesPerSample = Math.Max(1, inFormat.BitsPerSample / 8);
            int frameBytes = channels * bytesPerSample;
            int frameCount = e.BytesRecorded / frameBytes;
            double outputPerInput = outFormat.SampleRate / (double)Math.Max(1, inFormat.SampleRate);

            for (int frame = 0; frame < frameCount; frame++)
            {
                int offset = frame * frameBytes;
                // Always read only channels 0 & 1 (stereo mix) so loopback never feeds back our ch 2-3 haptics
                float left = ReadSample(e.Buffer, e.BytesRecorded, offset, inFormat);
                float right = channels > 1 ? ReadSample(e.Buffer, e.BytesRecorded, offset + bytesPerSample, inFormat) : left;

                resampleCredit += outputPerInput;
                while (resampleCredit >= 1.0)
                {
                    ProcessReactiveHapticsSample(left, right, outFormat.SampleRate, out float hLeft, out float hRight);
                    AppendHapticsFrame(hLeft, hRight, outFormat, provider);
                    resampleCredit -= 1.0;
                }
            }

            FlushScratch(provider);
        }

        private void ProcessReactiveHapticsSample(float left, float right, int sampleRate, out float outLeft, out float outRight)
        {
            int curBassFocus = Volatile.Read(ref bassFocus);
            float coeff48 = HapticsFilterCoeff(curBassFocus);
            float coeff = sampleRate == TargetSampleRate
                ? coeff48
                : 1.0f - MathF.Pow(1.0f - coeff48, TargetSampleRate / (float)Math.Max(8000, sampleRate));

            filterLeft += (left - filterLeft) * coeff;
            filterRight += (right - filterRight) * coeff;

            int curAttack = Volatile.Read(ref attack);
            int curRelease = Volatile.Read(ref release);
            envelopeLeft = FollowHapticsEnvelope(envelopeLeft, filterLeft, curAttack, curRelease);
            envelopeRight = FollowHapticsEnvelope(envelopeRight, filterRight, curAttack, curRelease);

            float peak = Math.Max(envelopeLeft, envelopeRight);
            float gateTarget = peak > HapticsGateThreshold ? 1.0f : 0.0f;
            float gateRate = gateTarget > gate ? HapticsGateOpenRate : HapticsGateCloseRate;
            gate += (gateTarget - gate) * gateRate;
            outputRamp = Math.Min(1.0f, outputRamp + HapticsOutputRampStep);

            int curResponse = Volatile.Read(ref response);
            float gain = (Volatile.Read(ref gainPercent) / 100.0f)
                * HapticsFocusGain(curBassFocus)
                * HapticsResponseGain(curResponse)
                * gate
                * outputRamp;
            float punch = HapticsResponsePunch(curResponse);

            outLeft = SoftClipUnit(filterLeft * gain * HapticsEnvelopePunch(envelopeLeft, punch));
            outRight = SoftClipUnit(filterRight * gain * HapticsEnvelopePunch(envelopeRight, punch));
        }

        private void AppendHapticsFrame(float hapticLeft, float hapticRight, WaveFormat format, BufferedWaveProvider provider)
        {
            int blockAlign = Math.Max(1, format.BlockAlign);
            int bytesPerSample = Math.Max(1, format.BitsPerSample / 8);

            if (scratchLength + blockAlign > scratchBuffer.Length)
            {
                FlushScratch(provider);
            }

            if (scratchLength + blockAlign > scratchBuffer.Length)
            {
                scratchBuffer = new byte[Math.Max(blockAlign, scratchBuffer.Length * 2)];
            }

            Array.Clear(scratchBuffer, scratchLength, blockAlign);
            int frameOffset = scratchLength;
            WriteSample(scratchBuffer, frameOffset + bytesPerSample * 2, format, hapticLeft);
            WriteSample(scratchBuffer, frameOffset + bytesPerSample * 3, format, hapticRight);
            scratchLength += blockAlign;
        }

        private void FlushScratch(BufferedWaveProvider provider)
        {
            if (scratchLength <= 0) return;

            // Prevent clock-drift queue buildup so audio haptics stay tightly synced (~10-15 ms).
            if (provider.BufferedDuration.TotalMilliseconds > 22.0)
            {
                provider.ClearBuffer();
            }

            provider.AddSamples(scratchBuffer, 0, scratchLength);
            scratchLength = 0;
        }

        private static MMDevice FindSourceRenderEndpoint(MMDeviceEnumerator enumerator, string preferredName)
        {
            if (!string.IsNullOrWhiteSpace(preferredName))
            {
                MMDevice[] devices = enumerator
                    .EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                    .ToArray();

                MMDevice selected = null;
                foreach (MMDevice dev in devices)
                {
                    try
                    {
                        if (string.Equals(dev.FriendlyName?.Trim(), preferredName, StringComparison.OrdinalIgnoreCase))
                        {
                            selected = dev;
                            break;
                        }
                    }
                    catch { }
                }

                foreach (MMDevice dev in devices)
                {
                    if (!ReferenceEquals(dev, selected))
                    {
                        try { dev.Dispose(); } catch { }
                    }
                }

                if (selected != null)
                {
                    return selected;
                }
            }

            return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        }

        private static MMDevice FindDualSense4ChEndpoint(MMDeviceEnumerator enumerator)
        {
            MMDevice[] devices = enumerator
                .EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                .ToArray();

            MMDevice selected = null;
            foreach (string alias in BridgeEndpointAliases)
            {
                foreach (MMDevice dev in devices)
                {
                    if (dev.FriendlyName != null &&
                        dev.FriendlyName.IndexOf(alias, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        try
                        {
                            if (dev.AudioClient.MixFormat.Channels >= 4)
                            {
                                selected = dev;
                                break;
                            }
                        }
                        catch { }
                    }
                }
                if (selected != null) break;
            }

            foreach (MMDevice dev in devices)
            {
                if (!ReferenceEquals(dev, selected))
                {
                    try { dev.Dispose(); } catch { }
                }
            }

            return selected;
        }

        private static byte[] BuildTestPulsePcm(WaveFormat format, int gainPercent)
        {
            const int prerollPackets = 3;
            const int pulsePackets = 36;
            const int neutralPackets = 5;
            const int baseAmplitude = 72;

            int framesPerPacket = Math.Max(1, (int)Math.Round(format.SampleRate * PicoInputBlockFrames / (double)TargetSampleRate));
            int packetTotal = prerollPackets + pulsePackets + neutralPackets;
            byte[] buffer = new byte[packetTotal * framesPerPacket * format.BlockAlign];
            int bytesPerSample = Math.Max(1, format.BitsPerSample / 8);
            int clampedGain = Math.Clamp(gainPercent, 0, 200);

            for (int packet = 0; packet < pulsePackets; packet++)
            {
                // Smooth fade-in / fade-out envelope matching DS5 Bridge TestHaptics
                int envPct;
                if (packet < 4) envPct = (packet + 1) * 25;
                else if (packet >= pulsePackets - 6) envPct = Math.Max(0, (pulsePackets - packet) * 16);
                else envPct = 100;

                float amplitude = Math.Clamp((baseAmplitude * (clampedGain / 100.0f) * (envPct / 100.0f)) / 127.0f, 0f, 1f);
                if (amplitude <= 0f) continue;

                bool positivePhase = ((pulsePackets - packet) & 1) != 0;
                float left = positivePhase ? amplitude : -amplitude;
                float right = positivePhase ? -amplitude : amplitude;

                int packetBase = (prerollPackets + packet) * framesPerPacket;
                for (int f = 0; f < framesPerPacket; f++)
                {
                    int frameOffset = (packetBase + f) * format.BlockAlign;
                    WriteSample(buffer, frameOffset + bytesPerSample * 2, format, left);
                    WriteSample(buffer, frameOffset + bytesPerSample * 3, format, right);
                }
            }

            return buffer;
        }

        private static float HapticsFilterCoeff(int bassFocus) => bassFocus switch
        {
            0 => 0.01039f,
            2 => 0.03095f,
            3 => 0.05123f,
            _ => 0.02074f
        };

        private static float HapticsFocusGain(int bassFocus) => bassFocus switch
        {
            0 => 1.35f,
            2 => 1.12f,
            3 => 0.92f,
            _ => 1.0f
        };

        private static float HapticsResponseGain(int response) => response switch
        {
            0 => 0.68f,
            2 => 1.0f,
            _ => 1.0f
        };

        private static float HapticsResponsePunch(int response) => response switch
        {
            0 => 0.0f,
            2 => 3.0f,
            _ => 1.5f
        };

        private static float HapticsEnvelopeAttackCoeff(int attack) => attack switch
        {
            0 => 0.20f,
            2 => 0.65f,
            3 => 0.90f,
            _ => HapticsEnvelopeAttackDefault
        };

        private static float HapticsEnvelopeReleaseCoeff(int release) => release switch
        {
            0 => 0.055f,
            2 => 0.012f,
            3 => 0.006f,
            _ => HapticsEnvelopeReleaseDefault
        };

        private static float FollowHapticsEnvelope(float current, float value, int attack, int release)
        {
            float target = Math.Abs(value);
            float rate = target > current
                ? HapticsEnvelopeAttackCoeff(attack)
                : HapticsEnvelopeReleaseCoeff(release);
            return current + ((target - current) * rate);
        }

        private static float HapticsEnvelopePunch(float envelope, float punch)
        {
            return 1.0f + (punch * Math.Clamp(envelope, 0.0f, 1.0f));
        }

        private static float SoftClipUnit(float value)
        {
            float x = Math.Clamp(value, -4.0f, 4.0f);
            float x2 = x * x;
            return Math.Clamp((x * (27.0f + x2)) / (27.0f + (9.0f * x2)), -1.0f, 1.0f);
        }

        private static float ReadSample(byte[] buffer, int byteCount, int offset, WaveFormat format)
        {
            if (offset < 0 || offset >= byteCount) return 0f;

            if (format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32 && offset + 3 < byteCount)
            {
                return Math.Clamp(BitConverter.ToSingle(buffer, offset), -1f, 1f);
            }

            return format.BitsPerSample switch
            {
                16 when offset + 1 < byteCount => BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(offset, 2)) / 32768f,
                24 when offset + 2 < byteCount => ReadInt24(buffer, offset) / 8388608f,
                32 when offset + 3 < byteCount && format.Encoding == WaveFormatEncoding.Pcm =>
                    BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(offset, 4)) / 2147483648f,
                32 when offset + 3 < byteCount => Math.Clamp(BitConverter.ToSingle(buffer, offset), -1f, 1f),
                _ => 0f
            };
        }

        private static int ReadInt24(byte[] buffer, int offset)
        {
            int value = buffer[offset] | (buffer[offset + 1] << 8) | (buffer[offset + 2] << 16);
            if ((value & 0x800000) != 0)
            {
                value |= unchecked((int)0xff000000);
            }
            return value;
        }

        private static void WriteSample(byte[] buffer, int offset, WaveFormat format, float sample)
        {
            if (offset < 0 || offset >= buffer.Length) return;

            sample = Math.Clamp(sample, -1.0f, 1.0f);
            if (format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32 && offset + 3 < buffer.Length)
            {
                BitConverter.TryWriteBytes(buffer.AsSpan(offset, 4), sample);
                return;
            }

            switch (format.BitsPerSample)
            {
                case 16 when offset + 1 < buffer.Length:
                    BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(offset, 2), (short)Math.Clamp((int)Math.Round(sample * 32767.0f), short.MinValue, short.MaxValue));
                    break;
                case 24 when offset + 2 < buffer.Length:
                    int v24 = Math.Clamp((int)Math.Round(sample * 8388607.0f), -8388608, 8388607);
                    buffer[offset] = (byte)(v24 & 0xFF);
                    buffer[offset + 1] = (byte)((v24 >> 8) & 0xFF);
                    buffer[offset + 2] = (byte)((v24 >> 16) & 0xFF);
                    break;
                case 32 when offset + 3 < buffer.Length && format.Encoding == WaveFormatEncoding.Pcm:
                    BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(offset, 4), (int)Math.Round(sample * 2147483647.0f));
                    break;
                case 32 when offset + 3 < buffer.Length:
                    BitConverter.TryWriteBytes(buffer.AsSpan(offset, 4), sample);
                    break;
            }
        }
    }
}
