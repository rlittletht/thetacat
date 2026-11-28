using MetadataExtractor;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Forms;
using Thetacat.Metatags.Model;
using Thetacat.Model.Mediatags;
using KeyValuePair = System.Collections.Generic.KeyValuePair;

namespace Thetacat.Model.Client;

public class Transformations
{
    public static Guid s_rotateTransform = BuiltinTags_Current.s_TransformRotateID;
    public static Guid s_mirrorTransform = BuiltinTags_Current.s_TransformMirrorID;
    public static Guid s_gammaTransform = BuiltinTags_Current.s_TransformGammaID;

    public static Dictionary<Guid, string> s_builtinTransforms =
        new Dictionary<Guid, string>
        {
            { s_rotateTransform, "Rotate" },
            { s_mirrorTransform, "Mirror" },
            { s_gammaTransform, "Gamma" }
        };

    private readonly Dictionary<Guid, string?> m_transformations = new();

    public static Transformations Empty => new Transformations();

    public bool IsEmpty => m_transformations.Count == 0;

    public IReadOnlyDictionary<Guid, string?> _Transformations => m_transformations;

    public Transformations()
    {
    }

    public Transformations(IReadOnlyCollection<MediaTag> transformTags)
    {
        foreach (MediaTag tag in transformTags)
        {
            m_transformations.Add(tag.Metatag.ID, tag.Value);
        }
    }

    // need a constructor from a mediaitem or a list of transform tags
    public Transformations(MediaItem item)
    {
        // for now we only have a few possible transformations
        int? rotate = item.TransformRotate;
        double? gamma = item.TransformGamma;

        if (rotate != null)
            m_transformations.Add(s_rotateTransform, rotate.ToString());
        if (item.TransformMirror)
            m_transformations.Add(s_mirrorTransform, null);
        if (gamma != null)
            m_transformations.Add(s_gammaTransform, gamma.Value.ToString(CultureInfo.InvariantCulture));
    }

    public bool Has(Guid transformId)
    {
        return m_transformations.ContainsKey(transformId);
    }

    public void Remove(Guid transformId)
    {
        m_transformations.Remove(transformId);
    }

    public void Add(Guid transformId, string? value)
    {
        m_transformations.Add(transformId, value);
    }
    
    public T Get<T>(Guid transformID, T defaultValue)
    {
        if (m_transformations.TryGetValue(transformID, out string? value))
        {
            if (value == null)
                return defaultValue;
            try
            {
                return (T)Convert.ChangeType(value, typeof(T), CultureInfo.InvariantCulture);
            }
            catch
            {
                return defaultValue;
            }
        }

        return defaultValue;
    }

    public void Set<T>(Guid transformID, T value)
    {
        if (value == null)
            Remove(transformID);
        else
            m_transformations[transformID] = Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    public Transformations(string transformationsKey)
    {
        if (transformationsKey != string.Empty)
        {
            string[] keys = transformationsKey.Split("-");

            foreach (string key in keys)
            {
                string[] pair = key.Split('@');

                string? value = pair.Length > 1 ? pair[1] : null;

                if (Guid.TryParse(pair[0], out Guid id))
                    m_transformations.Add(id, value);
            }
        }
    }

    /*----------------------------------------------------------------------------
        %%Function: TransformationsKey
        %%Qualified: Thetacat.Model.Client.Transformations.TransformationsKey

        Transformation tags stack (with their value), so we need to generate a
        unique key for each combination
    ----------------------------------------------------------------------------*/
    public string TransformationsKey
    {
        get
        {
            List<string> keys = new List<string>();

            foreach (KeyValuePair<Guid, string?> kvp in m_transformations)
            {
                if (kvp.Value != null)
                    keys.Add($"{kvp.Key:N}@{kvp.Value}");
                else
                    keys.Add($"{kvp.Key:N}");
            }

            return string.Join("-", keys);
        }
    }

    public bool IsEqualTransformations(Transformations other)
    {
        if (m_transformations.Count != other.m_transformations.Count)
            return false;

        foreach (KeyValuePair<Guid, string?> kvp in m_transformations)
        {
            if (!other.m_transformations.TryGetValue(kvp.Key, out string? otherValue))
                return false;

            if (kvp.Value == null && otherValue == null)
                continue;

            if (kvp.Value == null || otherValue == null)
                return false;

            if (string.CompareOrdinal(kvp.Value, otherValue) != 0)
                return false;
        }

        return true;
    }

    public bool IsEqualTransformations(string transformationsKey)
    {
        Transformations other = new Transformations(transformationsKey);

        return IsEqualTransformations(other);
    }

    public void EnumerateDifferences(Transformations target, Func<Guid, bool, string?, bool, string?, bool> callback)
    {
        foreach (KeyValuePair<Guid, string?> kvp in Transformations.s_builtinTransforms)
        {
            bool hasLeft = m_transformations.ContainsKey(kvp.Key);
            bool hasRight = target.m_transformations.ContainsKey(kvp.Key);
            
            m_transformations.TryGetValue(kvp.Key, out string? leftValue);
            target.m_transformations.TryGetValue(kvp.Key, out string? rightValue);

            // can't just compare the values -- null might mean "absent" or "set to null" which is different
            if (leftValue == rightValue && hasLeft == hasRight)
                continue;

            if (!callback(kvp.Key, hasLeft, leftValue, hasRight, rightValue))
                break;
        }
    }
    
    public string DescribeDiff(Transformations target)
    {
        List<string> diffs = new List<string>();

        foreach (KeyValuePair<Guid, string?> kvp in Transformations.s_builtinTransforms)
        {
            bool hasLeft = m_transformations.ContainsKey(kvp.Key);
            bool hasRight = target.m_transformations.ContainsKey(kvp.Key);
            
            if (!hasLeft && !hasRight)
                continue;
            
            m_transformations.TryGetValue(kvp.Key, out string? leftValue);
            target.m_transformations.TryGetValue(kvp.Key, out string? rightValue);

            // can't just compare the values -- null might mean "absent" or "set to null" which is different
            if (leftValue == rightValue && hasLeft == hasRight)
                continue;

            if (!hasRight)
            {
                diffs.Add($"Removed: {kvp.Value}");
                continue;
            }

            if (hasRight && rightValue == null)
                diffs.Add($"Added: {kvp.Value}");
            else
                diffs.Add($"Changed: {kvp.Value} {leftValue} -> {rightValue}");
        }

        return string.Join(", ", diffs);
    }
}
