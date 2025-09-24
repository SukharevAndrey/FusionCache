using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Extensions.Caching.Hybrid;
using ZiggyCreatures.Caching.Fusion.Serialization;

namespace ZiggyCreatures.Caching.Fusion.Internals.Distributed;

internal sealed class FusionCacheHybridSerializerAdapter
{
        private readonly IFusionCacheSerializer _serializer;
        private readonly Type _serializerType;
        private readonly object? _factoryInstance;
        private readonly MethodInfo? _factoryMethodDefinition;

        private readonly ConcurrentDictionary<Type, HybridSerializerInvoker?> _invokers;

        public FusionCacheHybridSerializerAdapter(IFusionCacheSerializer serializer)
        {
                _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
                _serializerType = _serializer.GetType();

                _invokers = new ConcurrentDictionary<Type, HybridSerializerInvoker?>();

                if (_serializer is IHybridCacheSerializerFactory factory)
                {
                        _factoryInstance = factory;
                        _factoryMethodDefinition = GetFactoryMethod(factory.GetType());
                }
                else if (typeof(IHybridCacheSerializerFactory).IsAssignableFrom(_serializerType))
                {
                        _factoryInstance = _serializer;
                        _factoryMethodDefinition = GetFactoryMethod(_serializerType);
                }
        }

        public bool CanSerialize<T>()
        {
                return GetHybridSerializer(typeof(T)) is not null;
        }

        public void Serialize<T>(IBufferWriter<byte> destination, T? value)
        {
                var invoker = GetHybridSerializer(typeof(T));
                if (invoker is null)
                        throw new InvalidOperationException($"A hybrid serializer for type {typeof(T).FullName} is not available.");

                invoker.Serialize(destination, value);
        }

        public T? Deserialize<T>(ReadOnlySequence<byte> source)
        {
                var invoker = GetHybridSerializer(typeof(T));
                if (invoker is null)
                        throw new InvalidOperationException($"A hybrid serializer for type {typeof(T).FullName} is not available.");

                return (T?)invoker.Deserialize(source);
        }

        private HybridSerializerInvoker? GetHybridSerializer(Type type)
        {
                return _invokers.GetOrAdd(type, CreateHybridSerializer);
        }

        private HybridSerializerInvoker? CreateHybridSerializer(Type targetType)
        {
                var serializerInstance = TryCreateSerializerViaFactory(targetType) ?? TryUseSerializerInstance(targetType);

                if (serializerInstance is null)
                        return null;

                return HybridSerializerInvoker.TryCreate(serializerInstance, targetType);
        }

        private object? TryUseSerializerInstance(Type targetType)
        {
                var interfaceType = typeof(IHybridCacheSerializer<>).MakeGenericType(targetType);

                if (interfaceType.IsAssignableFrom(_serializerType))
                        return _serializer;

                return null;
        }

        private object? TryCreateSerializerViaFactory(Type targetType)
        {
                if (_factoryInstance is null || _factoryMethodDefinition is null)
                        return null;

                MethodInfo factoryMethod;
                if (_factoryMethodDefinition.IsGenericMethodDefinition)
                {
                        factoryMethod = _factoryMethodDefinition.MakeGenericMethod(targetType);
                }
                else
                {
                        factoryMethod = _factoryMethodDefinition;
                }

                var parameters = new object?[] { null };
                var created = (bool)factoryMethod.Invoke(_factoryInstance, parameters)!;

                if (created)
                        return parameters[0];

                return null;
        }

        private static MethodInfo? GetFactoryMethod(Type factoryType)
        {
                return factoryType.GetMethods(BindingFlags.Instance | BindingFlags.Public)
                        .FirstOrDefault(m => m.IsGenericMethodDefinition && string.Equals(m.Name, "TryCreateSerializer", StringComparison.Ordinal));
        }

        private sealed class HybridSerializerInvoker
        {
                private readonly object _serializerInstance;
                private readonly Action<object, IBufferWriter<byte>, object?> _serialize;
                private readonly Func<object, ReadOnlySequence<byte>, object?> _deserialize;

                private HybridSerializerInvoker(object serializerInstance, Action<object, IBufferWriter<byte>, object?> serialize, Func<object, ReadOnlySequence<byte>, object?> deserialize)
                {
                        _serializerInstance = serializerInstance;
                        _serialize = serialize;
                        _deserialize = deserialize;
                }

                public static HybridSerializerInvoker? TryCreate(object serializerInstance, Type targetType)
                {
                        var serializerType = serializerInstance.GetType();
                        var interfaceType = typeof(IHybridCacheSerializer<>).MakeGenericType(targetType);

                        if (interfaceType.IsAssignableFrom(serializerType) == false)
                                return null;

                        var interfaceMap = serializerType.GetInterfaceMap(interfaceType);

                        MethodInfo? serializeImplementation = null;
                        MethodInfo? deserializeImplementation = null;

                        for (var i = 0; i < interfaceMap.InterfaceMethods.Length; i++)
                        {
                                var interfaceMethod = interfaceMap.InterfaceMethods[i];
                                if (string.Equals(interfaceMethod.Name, nameof(IHybridCacheSerializer<object>.Serialize), StringComparison.Ordinal))
                                {
                                        serializeImplementation = interfaceMap.TargetMethods[i];
                                }
                                else if (string.Equals(interfaceMethod.Name, nameof(IHybridCacheSerializer<object>.Deserialize), StringComparison.Ordinal))
                                {
                                        deserializeImplementation = interfaceMap.TargetMethods[i];
                                }
                        }

                        if (serializeImplementation is null || deserializeImplementation is null)
                                return null;

                        var serializerParameter = Expression.Parameter(typeof(object), "serializer");
                        var writerParameter = Expression.Parameter(typeof(IBufferWriter<byte>), "writer");
                        var valueParameter = Expression.Parameter(typeof(object), "value");

                        var typedSerializer = Expression.Convert(serializerParameter, serializerType);
                        var typedValue = Expression.Convert(valueParameter, targetType);

                        var serializeCall = Expression.Call(typedSerializer, serializeImplementation, writerParameter, typedValue);
                        var serializeLambda = Expression.Lambda<Action<object, IBufferWriter<byte>, object?>>(serializeCall, serializerParameter, writerParameter, valueParameter).Compile();

                        var sequenceParameter = Expression.Parameter(typeof(ReadOnlySequence<byte>), "sequence");
                        var deserializeCall = Expression.Call(typedSerializer, deserializeImplementation, sequenceParameter);
                        var boxedResult = Expression.Convert(deserializeCall, typeof(object));
                        var deserializeLambda = Expression.Lambda<Func<object, ReadOnlySequence<byte>, object?>>(boxedResult, serializerParameter, sequenceParameter).Compile();

                        return new HybridSerializerInvoker(serializerInstance, serializeLambda, deserializeLambda);
                }

                public void Serialize(IBufferWriter<byte> destination, object? value)
                {
                        _serialize(_serializerInstance, destination, value);
                }

                public object? Deserialize(ReadOnlySequence<byte> source)
                {
                        return _deserialize(_serializerInstance, source);
                }
        }
}
