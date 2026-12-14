using System;
using System.Collections.Generic;
using System.Reflection;

namespace WrathAccess.ModUI
{
    /// <summary>
    /// Late-bound access to another mod's objects. Third-party mods are optional and their types are
    /// mostly internal, so nothing of theirs is referenced at compile time: members are found by name
    /// once, cached, and a member that has gone missing (the mod was updated) is logged ONCE and then
    /// reads as null / does nothing — support for that mod degrades instead of throwing every frame.
    /// </summary>
    internal static class Reflect
    {
        private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        private static readonly Dictionary<string, MemberInfo> _members = new Dictionary<string, MemberInfo>();
        private static readonly Dictionary<string, MethodInfo> _methods = new Dictionary<string, MethodInfo>();
        private static readonly HashSet<string> _reported = new HashSet<string>();

        /// <summary>Forget everything (a module reload, or the other mod's assembly changed).</summary>
        public static void Reset()
        {
            _members.Clear();
            _methods.Clear();
            _reported.Clear();
        }

        private static void Missing(Type type, string what)
        {
            string key = type.FullName + "." + what;
            if (_reported.Add(key))
                Main.Log?.Error("[reflect] " + key + " not found (was that mod updated?)");
        }

        private static MemberInfo Member(Type type, string name)
        {
            string key = type.FullName + "." + name;
            MemberInfo m;
            if (_members.TryGetValue(key, out m)) return m;
            for (var t = type; t != null && m == null; t = t.BaseType)
                m = (MemberInfo)t.GetField(name, Any | BindingFlags.DeclaredOnly)
                    ?? t.GetProperty(name, Any | BindingFlags.DeclaredOnly);
            if (m == null) Missing(type, name);
            _members[key] = m;
            return m;
        }

        /// <summary>A field or property of <paramref name="target"/>'s type (any visibility), or of
        /// the Type itself when <paramref name="target"/> is a Type (a static member).</summary>
        public static object Get(object target, string name)
        {
            if (target == null) return null;
            var type = target as Type;
            object instance = type != null ? null : target;
            var m = Member(type ?? target.GetType(), name);
            try
            {
                if (m is FieldInfo f) return f.GetValue(instance);
                if (m is PropertyInfo p) return p.GetValue(instance, null);
            }
            catch (Exception e) { Report(type ?? target.GetType(), name, e); }
            return null;
        }

        public static bool Set(object target, string name, object value)
        {
            if (target == null) return false;
            var type = target as Type;
            object instance = type != null ? null : target;
            var m = Member(type ?? target.GetType(), name);
            try
            {
                if (m is FieldInfo f) { f.SetValue(instance, value); return true; }
                if (m is PropertyInfo p && p.CanWrite) { p.SetValue(instance, value, null); return true; }
            }
            catch (Exception e) { Report(type ?? target.GetType(), name, e); }
            return false;
        }

        public static bool Bool(object target, string name) => Get(target, name) as bool? ?? false;
        public static int Int(object target, string name, int fallback = 0) => Get(target, name) as int? ?? fallback;
        public static string Str(object target, string name) => Get(target, name) as string;

        /// <summary>The declared type of a field or property (for creating a value to put in it).</summary>
        public static Type TypeOf(object target, string name)
        {
            if (target == null) return null;
            var m = Member(target as Type ?? target.GetType(), name);
            if (m is FieldInfo f) return f.FieldType;
            if (m is PropertyInfo p) return p.PropertyType;
            return null;
        }

        /// <summary>Call a method by name; overloads are told apart by argument count and, where
        /// arguments are non-null, by their types. Returns null for a void method or a failure.</summary>
        public static object Call(object target, string name, params object[] args)
        {
            if (target == null) return null;
            var type = target as Type;
            object instance = type != null ? null : target;
            var owner = type ?? target.GetType();
            args = args ?? new object[0];
            string key = owner.FullName + "." + name + "/" + args.Length;
            MethodInfo method;
            if (!_methods.TryGetValue(key, out method))
            {
                for (var t = owner; t != null && method == null; t = t.BaseType)
                    foreach (var cand in t.GetMethods(Any | BindingFlags.DeclaredOnly))
                    {
                        if (cand.Name != name || cand.IsGenericMethodDefinition) continue;
                        var ps = cand.GetParameters();
                        if (ps.Length < args.Length) continue;
                        bool ok = true;
                        for (int i = 0; i < ps.Length && ok; i++)
                        {
                            if (i >= args.Length) ok = ps[i].IsOptional;
                            else if (args[i] != null && !ps[i].ParameterType.IsInstanceOfType(args[i])
                                     && !(Nullable.GetUnderlyingType(ps[i].ParameterType)?.IsInstanceOfType(args[i]) ?? false)) ok = false;
                        }
                        if (ok) { method = cand; break; }
                    }
                if (method == null) Missing(owner, name + "(" + args.Length + ")");
                _methods[key] = method;
            }
            if (method == null) return null;
            try
            {
                var ps = method.GetParameters();
                if (ps.Length != args.Length)
                {
                    var full = new object[ps.Length];
                    for (int i = 0; i < ps.Length; i++) full[i] = i < args.Length ? args[i] : ps[i].DefaultValue;
                    args = full;
                }
                return method.Invoke(instance, args);
            }
            catch (Exception e) { Report(owner, name, e.InnerException ?? e); }
            return null;
        }

        private static void Report(Type type, string name, Exception e)
        {
            string key = type.FullName + "." + name + "!";
            if (_reported.Add(key))
                Main.Log?.Error("[reflect] " + type.FullName + "." + name + " threw: " + e);
        }

        /// <summary>A loaded assembly by simple name, or null.</summary>
        public static Assembly Assembly(string simpleName)
        {
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                try { if (a.GetName().Name == simpleName) return a; }
                catch { /* dynamic assemblies */ }
            }
            return null;
        }

        /// <summary>Parse an enum of the other mod by member name.</summary>
        public static object Enum(Type enumType, string member)
        {
            try { return enumType != null ? System.Enum.Parse(enumType, member) : null; }
            catch { if (enumType != null) Missing(enumType, member); return null; }
        }
    }
}
