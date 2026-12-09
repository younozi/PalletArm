using System;
using System.Collections.Generic;
using PalletArm.Core.Abstractions;

namespace PalletArm.Tests
{
    /// <summary>假 IO：记录全部 DO 写入，DI 可由测试预设</summary>
    public sealed class FakeIoService : IIoService
    {
        public readonly List<KeyValuePair<string, bool>> OutputWrites = new List<KeyValuePair<string, bool>>();
        public readonly List<string> PathTriggers = new List<string>();
        public bool SimulatedInput = false;   // ReadInput 返回值
        public int WriteCount => OutputWrites.Count;
        public int MagnetOnCount { get; private set; }
        public int MagnetOffCount { get; private set; }

        public bool ReadInput(string signalName) => SimulatedInput;

        public void WriteOutput(string signalName, bool value)
        {
            OutputWrites.Add(new KeyValuePair<string, bool>(signalName, value));
            if (signalName.Contains("Magnet") || signalName.Contains("magnet"))
            {
                if (value) MagnetOnCount++; else MagnetOffCount++;
            }
        }

        public void TriggerIoOnPath(int pathId, double percent, string signalName, bool value)
        {
            PathTriggers.Add(string.Format("path={0} percent={1} io={2} v={3}", pathId, percent, signalName, value));
        }

        public IReadOnlyList<string> ListSignalNames(bool isInput)
            => new[] { isInput ? "DI_BoxAtStop" : "DO_Magnet", isInput ? "DI_x" : "DO_ConvStart" };
    }
}
