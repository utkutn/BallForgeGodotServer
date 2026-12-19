#nullable enable

using System;
using System.Text.Json;

public static class AbilityFactory
{
    public static IBallAbility? CreateAbility(string jsonString)
    {
        if (string.IsNullOrWhiteSpace(jsonString))
            return null;

        try
        {
            using JsonDocument document = JsonDocument.Parse(jsonString);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            if (!root.TryGetProperty("type", out JsonElement typeProp))
                return null;

            string type = typeProp.GetString() ?? string.Empty;
            return type switch
            {
                "damage" => CreateDamageAbility(root),
                "defense" => CreateDefenseAbility(root),
                "physics" => CreatePhysicsAbility(root),
                _ => null
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static DamageAbility CreateDamageAbility(JsonElement root)
    {
        int value = GetInt(root, "value");
        int aoe = GetInt(root, "aoe");
        int duration = GetInt(root, "duration");
        bool pierce = GetBool(root, "pierce");
        bool onStop = GetBool(root, "on_stop");
        string effect = GetString(root, "effect");
        onStop |= string.Equals(effect, "meteor_shower", StringComparison.OrdinalIgnoreCase);
        if (duration <= 0 && string.Equals(effect, "burn", StringComparison.OrdinalIgnoreCase))
            duration = 2;

        return new DamageAbility(value, aoe, duration, pierce, onStop, effect, GetFloat(root, "execute"), GetInt(root, "lifesteal"), GetFloat(root, "slow_percent"), GetInt(root, "slow_shots", 1));
    }

    private static DefenseAbility CreateDefenseAbility(JsonElement root)
    {
        int shield = GetInt(root, "shield");
        bool invulnerable = GetBool(root, "invulnerable");
        float invulnerableChance = invulnerable
            ? GetFloat(root, "invulnerable_chance", 1f)
            : 0f;
        float reflect = GetFloat(root, "reflect");
        bool onStop = GetBool(root, "on_stop");
        bool block = GetBool(root, "block");
        int threshold = GetInt(root, "threshold");
        int reduction = GetInt(root, "reduction");
        bool sturdy = GetBool(root, "sturdy");
        bool floatOnWater = GetBool(root, "float");
        bool softImpact = GetBool(root, "soft_impact");

        return new DefenseAbility(shield, invulnerable, invulnerableChance, reflect, onStop, block, threshold, reduction, sturdy, floatOnWater, softImpact);
    }

    private static PhysicsAbility CreatePhysicsAbility(JsonElement root)
    {
        float push = GetFloat(root, "push");
        bool pull = GetBool(root, "pull");
        float bounce = GetFloat(root, "bounce");
        float pushResist = GetFloat(root, "push_resist");
        bool softImpact = GetBool(root, "soft_impact");
        bool onStop = GetBool(root, "on_stop");
        float speed = GetFloat(root, "speed", 1f);
        float weight = GetFloat(root, "weight", 1f);
        float gravity = GetFloat(root, "gravity", 1f);
        float pullRadius = GetFloat(root, "pull_radius");
        bool storeImpact = GetBool(root, "store_impact");
        float releaseMultiplier = GetFloat(root, "release_multiplier", 1f);

        return new PhysicsAbility(push, pull, bounce, pushResist, softImpact, onStop, speed, weight, gravity, pullRadius, storeImpact, releaseMultiplier, GetFloat(root, "aoe"));
    }

    private static string GetString(JsonElement element, string propertyName, string defaultValue = "")
    {
        if (element.TryGetProperty(propertyName, out JsonElement property) && property.ValueKind == JsonValueKind.String)
            return property.GetString() ?? defaultValue;
        return defaultValue;
    }

    private static int GetInt(JsonElement element, string propertyName, int defaultValue = 0)
    {
        if (element.TryGetProperty(propertyName, out JsonElement property) && property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out int value))
            return value;
        return defaultValue;
    }

    private static float GetFloat(JsonElement element, string propertyName, float defaultValue = 0f)
    {
        if (element.TryGetProperty(propertyName, out JsonElement property) && property.ValueKind == JsonValueKind.Number && property.TryGetSingle(out float value))
            return value;
        return defaultValue;
    }

    private static bool GetBool(JsonElement element, string propertyName, bool defaultValue = false)
    {
        if (element.TryGetProperty(propertyName, out JsonElement property))
        {
            if (property.ValueKind == JsonValueKind.True) return true;
            if (property.ValueKind == JsonValueKind.False) return false;
            if (property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out int numeric))
                return numeric != 0;
            if (property.ValueKind == JsonValueKind.String && bool.TryParse(property.GetString(), out bool parsed))
                return parsed;
        }
        return defaultValue;
    }
}
