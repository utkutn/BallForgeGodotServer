#nullable enable

using System;
using System.Collections.Generic;
using System.Text.Json;
using Godot;

public static class CounterRules
{
    public static bool IsStrongAgainst(PoolBall attacker, PoolBall defender)
    {
        return HasTarget(attacker, defender, "strong_vs");
    }

    public static bool IsWeakAgainst(PoolBall attacker, PoolBall defender)
    {
        return HasTarget(attacker, defender, "weak_vs");
    }

    private static bool HasTarget(PoolBall source, PoolBall target, string listName)
    {
        int targetId = GetTemplateId(target);
        if (targetId <= 0 || !source.HasMeta("ability_json"))
            return false;
        try
        {
            using JsonDocument document = JsonDocument.Parse((string)source.GetMeta("ability_json"));
            if (!document.RootElement.TryGetProperty("counter", out JsonElement counter) ||
                !counter.TryGetProperty(listName, out JsonElement targets) || targets.ValueKind != JsonValueKind.Array)
                return false;
            foreach (JsonElement value in targets.EnumerateArray())
                if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int id) && id == targetId)
                    return true;
        }
        catch (JsonException) { return false; }
        catch (InvalidCastException) { return false; }
        return false;
    }
    public static bool HasEffect(PoolBall attacker, PoolBall defender, string effectName)
    {
        int defenderId = GetTemplateId(defender);
        if (defenderId <= 0 || string.IsNullOrWhiteSpace(effectName) || !attacker.HasMeta("ability_json") || !IsStrongAgainst(attacker, defender))
            return false;

        try
        {
            string json = (string)attacker.GetMeta("ability_json");
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (!root.TryGetProperty("counter", out JsonElement counter) ||
                counter.ValueKind != JsonValueKind.Object ||
                !counter.TryGetProperty("effects", out JsonElement effects) ||
                effects.ValueKind != JsonValueKind.Object ||
                !effects.TryGetProperty(effectName + "_vs", out JsonElement targets) ||
                targets.ValueKind != JsonValueKind.Array)
                return false;

            foreach (JsonElement target in targets.EnumerateArray())
            {
                if (target.ValueKind == JsonValueKind.Number && target.TryGetInt32(out int id) && id == defenderId)
                {
                    GD.Print($"[COUNTER] {GetTemplateId(attacker)} -> {defenderId}: {effectName}");
                    return true;
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }
        catch (InvalidCastException)
        {
            return false;
        }

        return false;
    }

    private static int GetTemplateId(PoolBall ball)
    {
        return ball.HasMeta("texture_idx") ? (int)ball.GetMeta("texture_idx") : 0;
    }
}