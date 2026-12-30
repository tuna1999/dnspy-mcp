using System;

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
