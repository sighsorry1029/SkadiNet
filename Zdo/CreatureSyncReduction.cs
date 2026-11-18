using System;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace SkadiNet
{
    internal enum CreatureSyncChannel { Position, TransformVelocity, BodyVelocity, Tilt }

    internal struct CreatureSyncChannelState
    {
        internal bool Initialized;
        internal bool Moving;
        internal bool Stopped;
        internal double LastWrite;

        internal bool Suppress(bool moving, bool stopped, bool smallChange, double now)
        {
            bool suppress = Initialized && !moving && !Moving && Stopped == stopped && smallChange &&
                            now >= LastWrite && now - LastWrite < 1.0;
            Initialized = true;
            Moving = moving;
            Stopped = stopped;
            if (!suppress) LastWrite = now;
            return suppress;
        }
    }

    internal sealed class CreatureSyncState
    {
        private bool _identified;
        private ZdoIdKey _id;
        private long _owner;
        private ushort _ownerRevision;
        private CreatureSyncChannelState _position, _transformVelocity, _bodyVelocity, _tilt;
        private int _pending;

        internal void Identify(ZdoIdKey id, long owner, ushort ownerRevision)
        {
            if (_identified && _id.Equals(id) && _owner == owner && _ownerRevision == ownerRevision) return;
            _identified = true;
            _id = id;
            _owner = owner;
            _ownerRevision = ownerRevision;
            _position = _transformVelocity = _bodyVelocity = _tilt = default;
            _pending = 0;
        }

        internal bool Suppress(CreatureSyncChannel channel, bool moving, bool stopped, bool smallChange, double now)
        {
            bool skip;
            switch (channel)
            {
                case CreatureSyncChannel.Position: skip = _position.Suppress(moving, stopped, smallChange, now); break;
                case CreatureSyncChannel.TransformVelocity: skip = _transformVelocity.Suppress(moving, stopped, smallChange, now); break;
                case CreatureSyncChannel.BodyVelocity: skip = _bodyVelocity.Suppress(moving, stopped, smallChange, now); break;
                default: skip = _tilt.Suppress(moving, stopped, smallChange, now); break;
            }
            int bit = 1 << (int)channel;
            if (skip) _pending |= bit;
            else _pending &= ~bit;
            return skip;
        }

        internal bool HasPending(CreatureSyncChannel channel) => (_pending & (1 << (int)channel)) != 0;

        internal void ResetTransform()
        {
            _position = _transformVelocity = default;
            _pending &= ~((1 << (int)CreatureSyncChannel.Position) | (1 << (int)CreatureSyncChannel.TransformVelocity));
        }
    }

    // Only known Character/ZSyncTransform call sites use this policy. No new wire format,
    // global ZDO threshold, rounded value or persistent ZDO data is introduced.
    internal static class CreatureSyncReduction
    {
        private static ConditionalWeakTable<object, CreatureSyncState> _states = new ConditionalWeakTable<object, CreatureSyncState>();
        private static readonly ConditionalWeakTable<object, CreatureSyncState>.CreateValueCallback NewState = _ => new CreatureSyncState();
        private static Type _characterType;
        private static Func<object, object> _character;
        private static Func<object, bool> _parentSync, _isPlayer, _isAttached, _isTeleporting, _isOwner;
        private static Func<object, Vector3> _velocity, _moveDir, _position;
        private static Func<object, ZdoIdKey> _id;
        private static Func<object, long> _owner;
        private static Func<object, ushort> _ownerRevision;
        private static Func<object, int, Vector3, Vector3> _getVector;
        private static Func<object, int, Quaternion, Quaternion> _getQuaternion;
        private static Action<object, Vector3> _setPosition;
        private static Action<object, int, Vector3> _setVector;
        private static Action<object, int, Quaternion> _setQuaternion;
        private static Action<object, Vector3> _cachePosition, _cacheTransformVelocity, _cacheBodyVelocity;
        private static Action<object, Quaternion> _cacheTilt;
        private static bool _ready, _loggedFailure;
        internal static MethodInfo OwnerSyncMethod, SyncVelocityMethod, GroundTiltMethod;
        internal static MethodInfo SetPositionMethod, SetVectorMethod, SetQuaternionMethod;
        internal static FieldInfo VelocityHashField, BodyVelocityHashField, TiltHashField;
        internal static FieldInfo PositionCacheField, TransformVelocityCacheField, BodyVelocityCacheField, TiltCacheField;
        internal static bool Ready => _ready;

        internal static void Initialize()
        {
            Shutdown();
            try
            {
                Type zdo = ReflectionCache.ZDOType ?? AccessTools.TypeByName("ZDO");
                // Resolve exact game names: a short-name search can select TextCore's
                // unrelated Character when the game type cannot be loaded.
                Type sync = zdo?.Assembly.GetType("ZSyncTransform", true);
                _characterType = zdo?.Assembly.GetType("Character", true);
                Type vars = zdo?.Assembly.GetType("ZDOVars", true);
                OwnerSyncMethod = RequireMethod(sync, "OwnerSync", typeof(void));
                SyncVelocityMethod = RequireMethod(_characterType, "SyncVelocity", typeof(void));
                GroundTiltMethod = RequireMethod(_characterType, "UpdateGroundTilt", typeof(void), typeof(float));
                SetPositionMethod = RequireMethod(zdo, "SetPosition", typeof(void), typeof(Vector3));
                SetVectorMethod = RequireMethod(zdo, "Set", typeof(void), typeof(int), typeof(Vector3));
                SetQuaternionMethod = RequireMethod(zdo, "Set", typeof(void), typeof(int), typeof(Quaternion));
                VelocityHashField = RequireField(vars, "s_velHash", typeof(int), true);
                BodyVelocityHashField = RequireField(vars, "s_bodyVelocity", typeof(int), true);
                TiltHashField = RequireField(vars, "s_tiltrot", typeof(int), true);
                PositionCacheField = RequireField(sync, "m_positionCached", typeof(Vector3));
                TransformVelocityCacheField = RequireField(sync, "m_velocityCached", typeof(Vector3));
                BodyVelocityCacheField = RequireField(_characterType, "m_bodyVelocityCached", typeof(Vector3));
                TiltCacheField = RequireField(_characterType, "m_tiltRotCached", typeof(Quaternion));
                _cachePosition = FieldSetter<Vector3>(PositionCacheField);
                _cacheTransformVelocity = FieldSetter<Vector3>(TransformVelocityCacheField);
                _cacheBodyVelocity = FieldSetter<Vector3>(BodyVelocityCacheField);
                _cacheTilt = FieldSetter<Quaternion>(TiltCacheField);
                _character = FieldGetter<object>(RequireField(sync, "m_character", _characterType));
                _parentSync = FieldGetter<bool>(RequireField(sync, "m_characterParentSync", typeof(bool)));
                _moveDir = FieldGetter<Vector3>(RequireField(_characterType, "m_moveDir", typeof(Vector3)));
                _isPlayer = Getter<bool>(RequireMethod(_characterType, "IsPlayer", typeof(bool)));
                _isAttached = Getter<bool>(RequireMethod(_characterType, "IsAttached", typeof(bool)));
                _isTeleporting = Getter<bool>(RequireMethod(_characterType, "IsTeleporting", typeof(bool)));
                _velocity = Getter<Vector3>(RequireMethod(_characterType, "GetVelocity", typeof(Vector3)));
                _isOwner = Getter<bool>(RequireMethod(zdo, "IsOwner", typeof(bool)));
                _owner = Getter<long>(RequireMethod(zdo, "GetOwner", typeof(long)));
                _ownerRevision = Getter<ushort>(RequireMethod(zdo, "get_OwnerRevision", typeof(ushort)));
                _position = Getter<Vector3>(RequireMethod(zdo, "GetPosition", typeof(Vector3)));
                _getVector = MethodDelegate<Func<object, int, Vector3, Vector3>>(RequireMethod(zdo, "GetVec3", typeof(Vector3), typeof(int), typeof(Vector3)));
                _getQuaternion = MethodDelegate<Func<object, int, Quaternion, Quaternion>>(RequireMethod(zdo, "GetQuaternion", typeof(Quaternion), typeof(int), typeof(Quaternion)));
                _setPosition = MethodDelegate<Action<object, Vector3>>(SetPositionMethod);
                _setVector = MethodDelegate<Action<object, int, Vector3>>(SetVectorMethod);
                _setQuaternion = MethodDelegate<Action<object, int, Quaternion>>(SetQuaternionMethod);
                var instance = Expression.Parameter(typeof(object), "zdo");
                Type idType = ReflectionCache.ZDOIDType ?? AccessTools.TypeByName("ZDOID");
                var uid = Expression.Field(Expression.Convert(instance, zdo), RequireField(zdo, "m_uid", idType));
                var ctor = typeof(ZdoIdKey).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(long), typeof(uint) }, null);
                _id = Expression.Lambda<Func<object, ZdoIdKey>>(Expression.New(ctor,
                    Expression.Call(uid, RequireMethod(idType, "get_UserID", typeof(long))),
                    Expression.Call(uid, RequireMethod(idType, "get_ID", typeof(uint)))), instance).Compile();
                _ready = true;
                ModConfig.Enabled.SettingChanged += SettingsChanged;
            }
            catch (Exception ex)
            {
                _ready = false;
                Plugin.Log?.LogWarning($"Creature sync reduction unavailable; original writes retained: {ex.Message}");
            }
        }

        internal static void Shutdown()
        {
            if (ModConfig.Enabled != null) ModConfig.Enabled.SettingChanged -= SettingsChanged;
            _ready = false;
            Reset();
        }

        internal static void Reset()
        {
            _states = new ConditionalWeakTable<object, CreatureSyncState>();
            _loggedFailure = false;
        }

        private static void SettingsChanged(object sender, EventArgs args) => Reset();

        // These wrappers decide before invoking the original setter. Setter exceptions are
        // never retried or swallowed; tentative state is discarded before rethrowing.
        internal static void WritePosition(object zdo, Vector3 value, object sync)
        {
            bool skip = false;
            try
            {
                if (TryContext(zdo, sync, true, out CreatureSyncState state, out bool moving, out bool stopped))
                    skip = state.Suppress(CreatureSyncChannel.Position, moving, stopped, SmallPosition(_position(zdo), value), Now());
            }
            catch (Exception ex) { Fail(ex); }
            if (skip) return;
            try { _setPosition(zdo, value); }
            catch { ForgetCaller(sync, true); throw; }
        }

        internal static void WriteTransformVelocity(object zdo, int hash, Vector3 value, object sync)
            => WriteVelocity(zdo, hash, value, sync, true, CreatureSyncChannel.TransformVelocity);

        internal static void WriteBodyVelocity(object zdo, int hash, Vector3 value, object character)
            => WriteVelocity(zdo, hash, value, character, false, CreatureSyncChannel.BodyVelocity);

        private static void WriteVelocity(object zdo, int hash, Vector3 value, object caller, bool transform, CreatureSyncChannel channel)
        {
            bool skip = false;
            try
            {
                if (TryContext(zdo, caller, transform, out CreatureSyncState state, out bool moving, out bool stopped))
                    skip = state.Suppress(channel, moving, stopped, SmallVelocity(_getVector(zdo, hash, Vector3.zero), value), Now());
            }
            catch (Exception ex) { Fail(ex); }
            if (skip) return;
            try { _setVector(zdo, hash, value); }
            catch { ForgetCaller(caller, transform); throw; }
        }

        internal static void WriteTilt(object zdo, int hash, Quaternion value, object character)
        {
            bool skip = false, decided = false;
            try
            {
                if (TryContext(zdo, character, false, out CreatureSyncState state, out bool moving, out bool stopped))
                {
                    decided = true;
                    skip = state.Suppress(CreatureSyncChannel.Tilt, moving, stopped, SmallTilt(_getQuaternion(zdo, hash, Quaternion.identity), value), Now());
                }
            }
            catch (Exception ex) { decided = false; Fail(ex); }
            if (skip) return;
            try
            {
                if (decided)
                {
                    using (new CreatureQuaternionWriteScope(zdo, hash)) _setQuaternion(zdo, hash, value);
                }
                else _setQuaternion(zdo, hash, value);
            }
            catch { ForgetCaller(character, false); throw; }
        }

        private static void ForgetCaller(object caller, bool transform)
        {
            // Original setters can fail before or after partial mutation. Never retry them
            // here, and never treat the failed attempt as a successfully published value.
            try
            {
                object character = transform ? _character(caller) : caller;
                if (character != null) _states.Remove(character);
            }
            catch { /* Preserve the original setter exception. */ }
        }

        // Keep the caller's comparison cache at the last accepted value while pending.
        // Otherwise vanilla would cache the skipped observation and never call us again
        // after it settles, making a time-based refresh impossible.
        internal static void CachePosition(object sync, Vector3 value)
        { if (!KeepCache(sync, true, CreatureSyncChannel.Position)) _cachePosition(sync, value); }
        internal static void CacheTransformVelocity(object sync, Vector3 value)
        { if (!KeepCache(sync, true, CreatureSyncChannel.TransformVelocity)) _cacheTransformVelocity(sync, value); }
        internal static void CacheBodyVelocity(object character, Vector3 value)
        { if (!KeepCache(character, false, CreatureSyncChannel.BodyVelocity)) _cacheBodyVelocity(character, value); }
        internal static void CacheTilt(object character, Quaternion value)
        { if (!KeepCache(character, false, CreatureSyncChannel.Tilt)) _cacheTilt(character, value); }

        private static bool KeepCache(object caller, bool transform, CreatureSyncChannel channel)
        {
            if (!_ready || !ModConfig.Enabled.Value) return false;
            try
            {
                object character = transform ? _character(caller) : caller;
                // Cache stores also run when the exact-value gate skipped the write, so
                // this observes parent-sync opt-out even on completely stable frames.
                if (transform && _parentSync(caller))
                {
                    if (character != null && _states.TryGetValue(character, out CreatureSyncState previous)) previous.ResetTransform();
                    return false;
                }
                return character != null && _states.TryGetValue(character, out CreatureSyncState state) && state.HasPending(channel);
            }
            catch (Exception ex) { Fail(ex); return false; }
        }

        private static bool TryContext(object zdo, object caller, bool transform, out CreatureSyncState state, out bool moving, out bool stopped)
        {
            state = null;
            moving = true;
            stopped = false;
            if (!_ready || !ModConfig.Enabled.Value || zdo == null || caller == null) return false;
            object character = transform ? _character(caller) : caller;
            // A relative parent can overwrite the same velocity key later in OwnerSync.
            // Leave that whole transform path alone, including its world position.
            if (transform && _parentSync(caller))
            {
                if (character != null && _states.TryGetValue(character, out CreatureSyncState previous)) previous.ResetTransform();
                return false;
            }
            if (character == null || !_characterType.IsInstanceOfType(character) ||
                _isPlayer(character) || _isAttached(character) || _isTeleporting(character) || !_isOwner(zdo))
            {
                if (character != null) _states.Remove(character);
                return false;
            }
            Vector3 velocity = _velocity(character), intent = _moveDir(character);
            moving = IsMoving(velocity, intent);
            stopped = Zero(velocity);
            ZdoIdKey id = _id(zdo);
            if (id.Id == 0) return false;
            state = _states.GetValue(character, NewState);
            state.Identify(id, _owner(zdo), _ownerRevision(zdo));
            return true;
        }

        internal static bool IsMoving(Vector3 velocity, Vector3 intent)
            => !Finite(velocity) || !Finite(intent) || !Zero(intent) || Square(velocity) >= 0.0025;

        internal static bool SmallPosition(Vector3 current, Vector3 next)
            => Finite(current) && Finite(next) && Square(next - current) < 0.0004;

        internal static bool SmallVelocity(Vector3 current, Vector3 next)
        {
            if (!Finite(current) || !Finite(next) || Zero(current) != Zero(next)) return false;
            // Preserve direction reversals as well as exact stops/restarts; never snap to 0.
            double dot = (double)current.x * next.x + (double)current.y * next.y + (double)current.z * next.z;
            return (Zero(current) || dot > 0) && Square(next - current) < 0.0025;
        }

        internal static bool SmallTilt(Quaternion current, Quaternion next)
        {
            double a = (double)current.x * current.x + (double)current.y * current.y + (double)current.z * current.z + (double)current.w * current.w;
            double b = (double)next.x * next.x + (double)next.y * next.y + (double)next.z * next.z + (double)next.w * next.w;
            if (double.IsNaN(a) || double.IsNaN(b) || Math.Abs(a - 1.0) > 0.0001 || Math.Abs(b - 1.0) > 0.0001) return false;
            double dot = Math.Abs((double)current.x * next.x + (double)current.y * next.y + (double)current.z * next.z + (double)current.w * next.w);
            return dot / Math.Sqrt(a * b) > 0.9999619230641713; // cos(1 degree / 2)
        }

        private static bool Zero(Vector3 v) => v.x == 0 && v.y == 0 && v.z == 0;
        private static bool Finite(Vector3 v) => !float.IsNaN(v.x) && !float.IsNaN(v.y) && !float.IsNaN(v.z) && !float.IsInfinity(v.x) && !float.IsInfinity(v.y) && !float.IsInfinity(v.z);
        private static double Square(Vector3 v) => (double)v.x * v.x + (double)v.y * v.y + (double)v.z * v.z;
        private static double Now() => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;
        private static void Fail(Exception ex)
        {
            if (!_loggedFailure) Plugin.Log?.LogWarning($"Creature sync check failed; original writes retained: {ex.Message}");
            _loggedFailure = true;
            _ready = false;
            _states = new ConditionalWeakTable<object, CreatureSyncState>();
        }

        private static MethodInfo RequireMethod(Type type, string name, Type result, params Type[] args)
        {
            MethodInfo method = type == null ? null : AccessTools.DeclaredMethod(type, name, args);
            if (method == null || method.IsStatic || method.ReturnType != result) throw new MissingMethodException(type?.FullName, name);
            return method;
        }

        private static FieldInfo RequireField(Type type, string name, Type value, bool isStatic = false)
        {
            FieldInfo field = type == null ? null : AccessTools.DeclaredField(type, name);
            if (field == null || field.FieldType != value || field.IsStatic != isStatic) throw new MissingFieldException(type?.FullName, name);
            return field;
        }

        private static Func<object, T> FieldGetter<T>(FieldInfo field)
        {
            var value = Expression.Parameter(typeof(object), "instance");
            return Expression.Lambda<Func<object, T>>(Expression.Convert(Expression.Field(Expression.Convert(value, field.DeclaringType), field), typeof(T)), value).Compile();
        }

        private static Action<object, T> FieldSetter<T>(FieldInfo field)
        {
            var instance = Expression.Parameter(typeof(object), "instance");
            var value = Expression.Parameter(typeof(T), "value");
            return Expression.Lambda<Action<object, T>>(Expression.Assign(Expression.Field(Expression.Convert(instance, field.DeclaringType), field), value), instance, value).Compile();
        }

        private static Func<object, T> Getter<T>(MethodInfo method) => MethodDelegate<Func<object, T>>(method);

        private static T MethodDelegate<T>(MethodInfo method) where T : Delegate
        {
            ParameterInfo[] signature = typeof(T).GetMethod("Invoke").GetParameters();
            var parameters = new ParameterExpression[signature.Length];
            for (int i = 0; i < parameters.Length; i++) parameters[i] = Expression.Parameter(signature[i].ParameterType, "p" + i);
            var arguments = new Expression[parameters.Length - 1];
            for (int i = 0; i < arguments.Length; i++) arguments[i] = parameters[i + 1];
            return Expression.Lambda<T>(Expression.Call(Expression.Convert(parameters[0], method.DeclaringType), method, arguments), parameters).Compile();
        }
    }
}
