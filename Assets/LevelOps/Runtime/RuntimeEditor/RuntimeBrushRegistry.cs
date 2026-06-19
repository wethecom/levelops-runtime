using System.Collections.Generic;
using UnityEngine;

namespace LevelOps
{
    /// <summary>
    /// Loads scatter Brush assets at runtime from a Resources folder (AssetDatabase
    /// is editor-only and cannot ship in a build). Brushes are grouped by their
    /// baked category for the palette UI.
    /// </summary>
    public class RuntimeBrushRegistry
    {
        public const string DefaultResourcesPath = "LevelOpsBrushes";

        public string ResourcesPath { get; private set; }
        public IReadOnlyList<Brush> AllBrushes => _all;
        public IReadOnlyDictionary<string, List<Brush>> Groups => _groups;

        private readonly List<Brush> _all = new List<Brush>();
        private readonly Dictionary<string, List<Brush>> _groups = new Dictionary<string, List<Brush>>();

        public void Load(string resourcesPath = DefaultResourcesPath)
        {
            ResourcesPath = resourcesPath;
            _all.Clear();
            _groups.Clear();

            Brush[] loaded = Resources.LoadAll<Brush>(resourcesPath);
            foreach (var b in loaded)
            {
                if (b == null) continue;
                _all.Add(b);

                string cat = string.IsNullOrEmpty(b.category) ? "Default" : b.category;
                if (!_groups.TryGetValue(cat, out var list))
                {
                    list = new List<Brush>();
                    _groups[cat] = list;
                }
                list.Add(b);
            }

            if (_all.Count == 0)
                Debug.LogWarning($"[LevelOps] RuntimeBrushRegistry loaded 0 brushes from Resources/{resourcesPath}. " +
                                 "Ensure scatter Brush assets live under a Resources folder with that path.");
        }
    }
}
