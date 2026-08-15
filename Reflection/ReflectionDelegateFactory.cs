using System;
using System.Linq.Expressions;
using System.Reflection;
using UnityEngine;

namespace SkadiNet
{
    internal static class ReflectionDelegateFactory
    {
        internal static Func<object, object> BoxedFieldGetter(FieldInfo field)
        {
            try
            {
                if (field == null) return null;
                ParameterExpression instance = Expression.Parameter(typeof(object), "instance");
                Expression target = field.IsStatic ? null : Expression.Convert(instance, field.DeclaringType);
                Expression body = Expression.Convert(Expression.Field(target, field), typeof(object));
                return Expression.Lambda<Func<object, object>>(body, instance).Compile();
            }
            catch { return null; }
        }

        internal static Func<object, float> SingleFieldGetter(FieldInfo field)
        {
            try
            {
                if (field == null || field.FieldType != typeof(float)) return null;
                ParameterExpression instance = Expression.Parameter(typeof(object), "instance");
                Expression target = field.IsStatic ? null : Expression.Convert(instance, field.DeclaringType);
                Expression body = Expression.Field(target, field);
                return Expression.Lambda<Func<object, float>>(body, instance).Compile();
            }
            catch { return null; }
        }

        internal static Func<object, object> BoxedInstanceMethod(MethodInfo method)
        {
            try
            {
                if (method == null || method.ContainsGenericParameters || method.GetParameters().Length != 0)
                    return null;

                ParameterExpression instance = Expression.Parameter(typeof(object), "instance");
                Expression target = method.IsStatic ? null : Expression.Convert(instance, method.DeclaringType);
                MethodCallExpression call = Expression.Call(target, method);
                Expression body = method.ReturnType == typeof(void)
                    ? Expression.Block(call, Expression.Constant(null))
                    : Expression.Convert(call, typeof(object));
                return Expression.Lambda<Func<object, object>>(body, instance).Compile();
            }
            catch { return null; }
        }

        internal static Func<object, Vector3> Vector3FieldGetter(FieldInfo field)
        {
            try
            {
                if (field == null || field.FieldType != typeof(Vector3)) return null;
                ParameterExpression instance = Expression.Parameter(typeof(object), "instance");
                Expression target = field.IsStatic ? null : Expression.Convert(instance, field.DeclaringType);
                Expression body = Expression.Field(target, field);
                return Expression.Lambda<Func<object, Vector3>>(body, instance).Compile();
            }
            catch { return null; }
        }

        internal static Func<object, Vector3> Vector3InstanceMethod(MethodInfo method)
        {
            try
            {
                if (method == null || method.ContainsGenericParameters || method.ReturnType != typeof(Vector3) || method.GetParameters().Length != 0)
                    return null;

                ParameterExpression instance = Expression.Parameter(typeof(object), "instance");
                Expression target = method.IsStatic ? null : Expression.Convert(instance, method.DeclaringType);
                return Expression.Lambda<Func<object, Vector3>>(Expression.Call(target, method), instance).Compile();
            }
            catch { return null; }
        }

        internal static Func<object, object, object> BoxedInstanceMethod1(MethodInfo method)
        {
            try
            {
                if (method == null || method.ContainsGenericParameters || method.GetParameters().Length != 1)
                    return null;

                ParameterExpression instance = Expression.Parameter(typeof(object), "instance");
                ParameterExpression argument = Expression.Parameter(typeof(object), "argument");
                Expression target = method.IsStatic ? null : Expression.Convert(instance, method.DeclaringType);
                MethodCallExpression call = Expression.Call(target, method, Expression.Convert(argument, method.GetParameters()[0].ParameterType));
                Expression body = method.ReturnType == typeof(void)
                    ? Expression.Block(call, Expression.Constant(null))
                    : Expression.Convert(call, typeof(object));
                return Expression.Lambda<Func<object, object, object>>(body, instance, argument).Compile();
            }
            catch { return null; }
        }

        internal static Func<object, bool> BooleanInstanceMethod(MethodInfo method)
        {
            try
            {
                if (method == null || method.ContainsGenericParameters || method.ReturnType != typeof(bool) || method.GetParameters().Length != 0)
                    return null;

                ParameterExpression instance = Expression.Parameter(typeof(object), "instance");
                Expression target = Expression.Convert(instance, method.DeclaringType);
                return Expression.Lambda<Func<object, bool>>(Expression.Call(target, method), instance).Compile();
            }
            catch { return null; }
        }

        internal static Func<object, int> Int32InstanceMethod(MethodInfo method)
        {
            try
            {
                if (method == null || method.ContainsGenericParameters || method.ReturnType != typeof(int) || method.GetParameters().Length != 0)
                    return null;

                ParameterExpression instance = Expression.Parameter(typeof(object), "instance");
                Expression target = Expression.Convert(instance, method.DeclaringType);
                return Expression.Lambda<Func<object, int>>(Expression.Call(target, method), instance).Compile();
            }
            catch { return null; }
        }

    }
}
