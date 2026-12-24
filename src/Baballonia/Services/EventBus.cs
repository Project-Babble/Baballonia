using System;
using System.Collections.Generic;

namespace Baballonia.Services;

public interface IEventBus
{
    void Subscribe<T>(Action<T> callback);

    void Unsubscribe<T>(Action<T> callback);

    void Publish<T>(T data);
}

public interface IFacePipelineEventBus : IEventBus
{
}

public interface IEyePipelineEventBus : IEventBus
{
}

public class FacePipelineEventBus : GenericEventBus, IFacePipelineEventBus
{
}

public class EyePipelineEventBus : GenericEventBus, IEyePipelineEventBus
{
}

public class GenericEventBus : IEventBus
{
    private readonly Dictionary<Type, List<Delegate>> _subscribers = new();
    private readonly object _lock = new();

    // A subscription made after this check starts with the next frame.
    internal bool HasSubscribers<T>()
    {
        lock (_lock)
            return _subscribers.ContainsKey(typeof(T));
    }

    public void Subscribe<T>(Action<T> callback)
    {
        lock (_lock)
        {
            if (!_subscribers.TryGetValue(typeof(T), out var list))
            {
                list = new List<Delegate>();
                _subscribers[typeof(T)] = list;
            }

            list.Add(callback);
        }
    }

    public void Unsubscribe<T>(Action<T> callback)
    {
        lock (_lock)
        {
            if (_subscribers.TryGetValue(typeof(T), out var list))
            {
                list.Remove(callback);
                if (list.Count == 0)
                    _subscribers.Remove(typeof(T));
            }
        }
    }

    public void Publish<T>(T data)
    {
        lock (_lock)
        {
            if (_subscribers.TryGetValue(typeof(T), out var list))
            {
                foreach (var callback in list)
                    ((Action<T>)callback)(data);
            }
        }
    }
}
