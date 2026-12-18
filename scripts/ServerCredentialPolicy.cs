using System;

public static class ServerCredentialPolicy
{
    public static bool IsValidGameServerKey(string key)
    {
        if (key == null || key.Length != 43) return false;
        foreach (char character in key)
        {
            bool isAsciiAlphaNumeric =
                (character >= 'A' && character <= 'Z')
                || (character >= 'a' && character <= 'z')
                || (character >= '0' && character <= '9');
            if (!isAsciiAlphaNumeric && character != '_' && character != '-') return false;
        }
        return true;
    }
}
