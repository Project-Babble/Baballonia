using System;
using System.Threading;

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
    private static int _nextSlot;

    private static class Slot<T>
    {
        public static readonly int Index = Interlocked.Increment(ref _nextSlot) - 1;
    }

    private readonly object _lock = new();
    private volatile object?[] _slots = new object?[16];

    // A subscription made after this check starts with the next frame.
    internal bool HasSubscribers<T>()
    {
        var slots = _slots;
        var index = Slot<T>.Index;
        return (uint)index < (uint)slots.Length &&
               Volatile.Read(ref slots[index]) is Action<T>[] { Length: > 0 };
    }

    public void Subscribe<T>(Action<T> callback)
    {
        var index = Slot<T>.Index;
        lock (_lock)
        {
            var slots = EnsureCapacity(index);
            var existing = slots[index] as Action<T>[];
            Action<T>[] updated;
            if (existing == null)
            {
                updated = [callback];
            }
            else
            {
                updated = new Action<T>[existing.Length + 1];
                Array.Copy(existing, updated, existing.Length);
                updated[existing.Length] = callback;
            }
            Volatile.Write(ref slots[index], updated);
        }
    }

    public void Unsubscribe<T>(Action<T> callback)
    {
        var index = Slot<T>.Index;
        lock (_lock)
        {
            var slots = _slots;
            if ((uint)index >= (uint)slots.Length || slots[index] is not Action<T>[] existing)
                return;

            var pos = Array.IndexOf(existing, callback);
            if (pos < 0)
                return;

            if (existing.Length == 1)
            {
                Volatile.Write(ref slots[index], null);
                return;
            }

            var updated = new Action<T>[existing.Length - 1];
            if (pos > 0)
                Array.Copy(existing, 0, updated, 0, pos);
            if (pos < existing.Length - 1)
                Array.Copy(existing, pos + 1, updated, pos, existing.Length - pos - 1);
            Volatile.Write(ref slots[index], updated);
        }
    }

    public void Publish<T>(T data)
    {
        var slots = _slots;
        var index = Slot<T>.Index;
        if ((uint)index >= (uint)slots.Length)
            return;

        if (Volatile.Read(ref slots[index]) is not Action<T>[] handlers)
            return;

        for (int i = 0; i < handlers.Length; i++)
            handlers[i](data);
    }

    private object?[] EnsureCapacity(int index)
    {
        var slots = _slots;
        if ((uint)index < (uint)slots.Length)
            return slots;

        var newLength = slots.Length;
        while (newLength <= index)
            newLength *= 2;
        var resized = new object?[newLength];
        Array.Copy(slots, resized, slots.Length);
        _slots = resized;
        return resized;
    }
}
