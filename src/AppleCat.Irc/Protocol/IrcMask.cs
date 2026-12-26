namespace AppleCat.Irc.Protocol;

/// <summary>Masks such as <c>*!*@example.com</c>, where * is anything and ? is any one character.</summary>
public static class IrcMask
{
    /// <summary>True when the text fits the whole mask.</summary>
    public static bool IsMatch(string mask, string text, CaseMapping mapping)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        mask = mapping.Fold(mask);
        text = mapping.Fold(text);
        int m = 0, t = 0, star = -1, resume = 0;

        // Going back only to the latest star keeps this quick for any mask.
        while (t < text.Length)
        {
            if (m < mask.Length && mask[m] == '*')
            {
                star = m++;
                resume = t;
            }
            else if (m < mask.Length && (mask[m] == '?' || mask[m] == text[t]))
            {
                m++;
                t++;
            }
            else if (star >= 0)
            {
                m = star + 1;
                t = ++resume;
            }
            else
            {
                return false;
            }
        }

        return mask.AsSpan(m).TrimStart('*').IsEmpty;
    }
}
