using System;

// Classes that load a resource by their own name, as WinForms forms do, or by a fixed string.
namespace FormNS {
    public class Panel {
        public class Dialog { }
    }

    public static class Strings {
        public static string? Text => new System.Resources.ResourceManager("FormNS.Strings", typeof(Strings).Assembly).GetString("Text");
    }

    public static class FormRunner {
        public static string Run() => string.Join(" ", Text(typeof(Panel)), Text(typeof(Panel.Dialog)), Strings.Text);
        private static string? Text(Type form) => new System.Resources.ResourceManager(form).GetString("Text");
    }
}

// Methods whose names are tied together by overrides and interfaces; see RenameFamilyTests.
namespace FamilyNS {
    public interface IPlain { string Do(); }
    public interface ISub : IPlain { }
    public interface IGeneric<T> { string Do(T x); }
    public interface IHidden { string Hid(); }

    public class Implicit : ISub { public string Do() => "implicit"; }

    public class Explicit : IPlain, IGeneric<int> {
        string IPlain.Do() => "explicit";
        string IGeneric<int>.Do(int x) => "explicit-generic";
        public virtual string Do() => "own";
    }

    public class Mixed : IGeneric<int>, IGeneric<string> {
        string IGeneric<int>.Do(int x) => "int";
        public string Do(string x) => "string";
    }

    public class Base<A, B> { public virtual string Vm(A a, B b) => "base"; }
    public class Mid<A, B> : Base<B, A> { public override string Vm(B a, A b) => "mid"; }
    public class Leaf : Mid<int, string> {
        public override string Vm(string a, int b) => "leaf";
        public virtual string Vm(int a, string b) => "unrelated";
    }

    public class Holder { public string Hid() => "holder"; }
    public class Inherits : Holder, IHidden { }

    public interface IBaseDim { string Dim(); }
    public interface IDim : IBaseDim { string IBaseDim.Dim() => "dim"; }
    public class UsesDim : IDim { }

    public class Outside : IDisposable, IComparable {
        public void Dispose() { }
        public virtual string Extra() => "extra";
        public override string ToString() => "outside";
        int IComparable.CompareTo(object? other) => 7;
    }

    public class Shell<T> {
        public interface INode { string In(T x); }
        public class Node : INode { public virtual string In(T x) => "node"; }
        public class Sub : Node {
            public override string In(T x) => "sub";
            public class Deep { public string Go() => "deep"; }
        }
    }

    [AttributeUsage(AttributeTargets.Class)]
    public class KindAttribute : Attribute {
        public Type Type { get; }
        public Type[]? Types { get; set; }
        public object? Boxed { get; set; }
        public KindAttribute(Type type) => Type = type;
    }

    [Kind(typeof(Node), Types = new[] { typeof(Shell<Node[]>.Node) }, Boxed = Color.Red)]
    public class Crate {
        public enum Color { None, Red }
        public class Node { public string In(int x) => "crate"; }
    }

    public static class NestedRunner {
        public static string Run() => string.Join(" ",
            ((Shell<int>.INode)new Shell<int>.Node()).In(1), ((Shell<string>.INode)new Shell<string>.Sub()).In(""),
            new Shell<int>.Sub.Deep().Go(), new Crate.Node().In(1),
            Kind.Type == typeof(Crate.Node), Kind.Types![0] == typeof(Shell<Crate.Node[]>.Node), Kind.Boxed is Crate.Color.Red);

        private static KindAttribute Kind => (KindAttribute)Attribute.GetCustomAttribute(typeof(Crate), typeof(KindAttribute))!;
    }

    public static class Runner {
        public static string Run() => string.Join(" ",
            ((IPlain)new Implicit()).Do(), new Implicit().Do(),
            ((IPlain)new Explicit()).Do(), ((IGeneric<int>)new Explicit()).Do(1), new Explicit().Do(),
            ((IGeneric<int>)new Mixed()).Do(1), ((IGeneric<string>)new Mixed()).Do(""),
            new Base<int, int>().Vm(1, 1), ((Base<string, int>)new Mid<int, string>()).Vm("", 1),
            ((Base<string, int>)new Leaf()).Vm("", 1), new Leaf().Vm(1, ""),
            ((IHidden)new Inherits()).Hid(), new Outside(), new Outside().Extra(), ((IComparable)new Outside()).CompareTo(null),
            ((IBaseDim)new UsesDim()).Dim());
    }
}
