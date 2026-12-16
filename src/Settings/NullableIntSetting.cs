using Newtonsoft.Json.Linq;
using UnityEngine;

namespace WrathAccess.Settings
{
    /// <summary>
    /// An integer override that inherits from a <see cref="Fallback"/> setting — the int counterpart of
    /// <see cref="NullableBoolSetting"/>. Stores <c>int?</c>: null = inherit, a value = explicit override.
    /// The menu renders it as a slider over the RESOLVED value (the user never sees a raw "inherit" slot);
    /// stepping writes an explicit value, the secondary action <see cref="Reset"/>s back to inherit, and
    /// only an explicit value is persisted (null isn't). Used for per-speech-config handler params (SAPI
    /// rate/volume/boost) that follow the default config until deliberately overridden.
    /// </summary>
    public sealed class NullableIntSetting : Setting, INullableSetting
    {
        public IntSetting Fallback { get; }
        public int? LocalValue { get; private set; }
        public int Min { get; }
        // The out-of-box state: null = inherit (the norm), or a value of its own.
        private readonly int? _default;
        public int Max { get; }
        public int Step { get; }

        public NullableIntSetting(string key, string label, IntSetting fallback, int min, int max,
            int step = 1, string localizationKey = "", int? defaultValue = null) : base(key, label, localizationKey)
        {
            _default = defaultValue;
            LocalValue = defaultValue;
            Fallback = fallback;
            Min = min;
            Max = max;
            Step = Mathf.Max(1, step);
        }

        public bool IsOverridden => LocalValue.HasValue;

        /// <summary>The value that takes effect: explicit override if set, else the fallback's value.</summary>
        /// <summary>Where the inherited value comes from when it is not one plain setting (a chain
        /// of layers, as in the event settings). When set it replaces <see cref="Fallback"/>.</summary>
        public System.Func<int> ResolveInherited;

        public int Resolved => Mathf.Clamp(LocalValue ?? (ResolveInherited != null ? ResolveInherited() : (Fallback?.Get() ?? Min)), Min, Max);

        public void SetExplicit(int value)
        {
            value = Mathf.Clamp(value, Min, Max);
            if (LocalValue == value) return;
            LocalValue = value;
            ModSettings.MarkDirty();
        }

        public override void ResetToDefault()
        {
            if (_default.HasValue) SetExplicit(_default.Value); else Reset();
        }

        /// <summary>Clear the override so it follows the fallback again.</summary>
        public void Reset()
        {
            if (!LocalValue.HasValue) return;
            LocalValue = null;
            ModSettings.MarkDirty();
        }

        // Inheriting is not saved, unless the default is a value: then it has to be said.
        public override object BoxedValue => LocalValue.HasValue ? (object)LocalValue.Value
            : _default.HasValue ? JValue.CreateNull() : null;

        public override void LoadValue(object value)
        {
            if (value == null) LocalValue = null; // how a saved null arrives
            else if (value is JToken t)
            {
                if (t.Type == JTokenType.Integer || t.Type == JTokenType.Float)
                    LocalValue = Mathf.Clamp(t.Value<int>(), Min, Max);
                else if (t.Type == JTokenType.Null) LocalValue = null;
            }
        }
    }
}
