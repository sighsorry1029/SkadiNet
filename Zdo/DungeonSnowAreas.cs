using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace SkadiNet
{
    // TerrainComp on a vanilla heightmap is at the zone center. The owner's snow check
    // needs every valid instance in its zone and the eight neighboring zones, at any height.
    internal sealed class DungeonSnowAreas
    {
        private readonly bool _checksInstances;
        private readonly Func<object> _getWorld;
        private readonly Func<Vector3, Vector3> _getZoneCenter;
        private readonly Func<object, Vector3, bool> _isSnowBiome;
        private readonly Vector3 _east;
        private readonly Vector3 _north;
        private readonly Dictionary<Vector3, bool> _areas = new Dictionary<Vector3, bool>();
        private readonly WeakReference _cachedWorld = new WeakReference(null);
        private bool _queryFailed;

        internal DungeonSnowAreas()
        {
            const BindingFlags instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            _checksInstances = AccessTools.TypeByName("TerrainComp")?.GetMethod("IsAreaReadyForSnow", instance, null, Type.EmptyTypes, null) != null;
            if (!_checksInstances) return;

            try
            {
                Type zoneSystem = AccessTools.TypeByName("ZoneSystem");
                MethodInfo getZone = zoneSystem.GetMethod("GetZone", new[] { typeof(Vector3) });
                Type zone = getZone.ReturnType;
                MethodInfo zonePos = zoneSystem.GetMethod("GetZonePos", new[] { zone });
                ParameterExpression position = Expression.Parameter(typeof(Vector3), "position");
                _getZoneCenter = Expression.Lambda<Func<Vector3, Vector3>>(
                    Expression.Call(zonePos, Expression.Call(getZone, position)), position).Compile();

                Vector3 Center(int x, int y) => (Vector3)zonePos.Invoke(null, new[] { Activator.CreateInstance(zone, x, y) });
                Vector3 origin = Center(0, 0);
                _east = Center(1, 0) - origin;
                _north = Center(0, 1) - origin;

                Type generator = AccessTools.TypeByName("WorldGenerator");
                MethodInfo getWorld = generator.GetProperty("instance").GetGetMethod();
                MethodInfo getBiome = generator.GetMethod("GetBiome", new[] { typeof(float), typeof(float), typeof(float), typeof(bool) });
                object deepNorth = Enum.Parse(getBiome.ReturnType, "DeepNorth");
                ParameterExpression world = Expression.Parameter(typeof(object), "world");
                _isSnowBiome = Expression.Lambda<Func<object, Vector3, bool>>(
                    Expression.Equal(Expression.Call(Expression.Convert(world, generator), getBiome,
                            Expression.Field(position, "x"), Expression.Field(position, "z"),
                            Expression.Constant(getBiome.GetParameters()[2].DefaultValue),
                            Expression.Constant(getBiome.GetParameters()[3].DefaultValue)),
                        Expression.Constant(deepNorth)), world, position).Compile();
                _getWorld = (Func<object>)getWorld.CreateDelegate(typeof(Func<object>));
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning("Dungeon layer filtering will retain both layers for snow readiness: " + ex.Message);
            }
        }

        internal void Clear()
        {
            _cachedWorld.Target = null;
            _queryFailed = false;
            _areas.Clear();
        }

        internal object BeginBatch()
        {
            if (_queryFailed || _getWorld == null) return null;
            try
            {
                object world = _getWorld();
                if (!ReferenceEquals(world, _cachedWorld.Target))
                {
                    _areas.Clear();
                    _cachedWorld.Target = world;
                }
                return world;
            }
            catch (Exception ex)
            {
                DeferToGame(ex);
                return null;
            }
        }

        internal bool RequiresBothLayers(object world, Vector3 position)
        {
            if (!_checksInstances) return false;
            if (world == null || _queryFailed) return true;

            try
            {
                Vector3 center = _getZoneCenter(position);
                if (_areas.TryGetValue(center, out bool keep)) return keep;
                // Bound memory when a server streams to many traveling peers.
                if (_areas.Count >= 1024) _areas.Clear();
                for (int x = -1; x <= 1 && !keep; x++)
                    for (int y = -1; y <= 1 && !keep; y++)
                        keep = _isSnowBiome(world, center + _east * x + _north * y);
                _areas.Add(center, keep);
                return keep;
            }
            catch (Exception ex)
            {
                DeferToGame(ex);
                return true;
            }
        }

        private void DeferToGame(Exception ex)
        {
            _queryFailed = true;
            Plugin.Log?.LogWarning("Dungeon layer filtering will retain both layers until the next scene: " + ex.Message);
        }
    }
}
