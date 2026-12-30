using System;
using System.Collections.Generic;

// Shapes that are hard to patch from C#; see IlPatchToolsTests.
namespace PatchNS {
    public class Box<T> where T : class {
        private T _item;
        public Box(T item) { _item = item; }
        public T Swap<U>(U[] others, ref int count, out string text) where U : struct { text = ""; return null!; }

        public class Inner<V> {
            public KeyValuePair<T, V> Pair(T key, V value) => default;
        }
    }

    public struct Point {
        public int X;
        public int Bump(int[][,] grid) => 0;
    }

    public class Plain {
        private int _secret = 5;
        public int Secret() => _secret;
        public static int Answer() => 1;
        public static int Length(string s) => s.Length;
        public static T Same<T>(T value) => value;
        public static int Parse(string s) {
            try { return int.Parse(s); }
            catch (FormatException) { return -1; }
        }
    }
}
