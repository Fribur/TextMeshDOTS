using System;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;

namespace TextMeshDOTS
{
    [Serializable]
    [InternalBufferCapacity(0)]
    public struct FontLoadDescription : IEquatable<FontLoadDescription>, IBufferElementData
    {
        /// <summary>
        /// The file path for a streaming asset or filesystem font. For streaming assets, this relative to the streaming asset folder.
        /// This is the project path for system fonts, and is otherwise ignored.
        /// </summary>
        public FixedString512Bytes filePath;
        /// <summary>
        /// True if this is a streaming asset file.
        /// </summary>
        public bool streamingAssetLocationValidated;
        /// <summary>
        /// True if this is a system font file.
        /// </summary>
        public bool isSystemFont;
        /// <summary>
        /// If the file contains multiple faces, then this is the index of the face within the file.
        /// </summary>
        public int faceIndexInFile;

        //face Information
        public FixedString128Bytes fontFamily;
        public FixedString128Bytes fontSubFamily;
        public FixedString128Bytes typographicFamily;
        public FixedString128Bytes typographicSubfamily;
        public float defaultWeight;
        public float defaultWidth;
        public bool isItalic;
        public float slant;
        public readonly FontLookupKey fontLookupKey => new FontLookupKey(fontFamily, typographicFamily, defaultWeight, defaultWidth, isItalic, slant);

        public override bool Equals(object obj)
        {
            if (obj is FontLoadDescription item)
            {
                return Equals(item);
            }
            return false;
        }
        public bool Equals(FontLoadDescription other)
        {
            return fontLookupKey == other.fontLookupKey;
        }
        public override int GetHashCode()
        {
             return fontLookupKey.GetHashCode();
        }

        public static bool operator ==(FontLoadDescription target, FontLoadDescription other) {
            return target.Equals(other);
        }
        public static bool operator !=(FontLoadDescription target, FontLoadDescription other) {
            return !target.Equals(other);
        }
        public override string ToString()
        {
            if (typographicFamily != "")
                return $"{fontFamily} - {fontSubFamily} (typographic: {typographicFamily} - {typographicSubfamily})";
            else
                return $"{fontFamily} - {fontSubFamily}";
        }
    }
}
