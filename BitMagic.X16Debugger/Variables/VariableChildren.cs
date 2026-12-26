using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;
using static Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages.VariablePresentationHint;

namespace BitMagic.X16Debugger.Variables;

public class VariableChildren : VariableItem
{
    private Dictionary<string, IVariableItem>? _children;

    // Children made when they're asked for, eg a struct's fields. If cacheChildren is false they're made again each
    // time, for a pointer whose target can change.
    private readonly Func<IVariableItem[]>? _childFactory;
    private readonly bool _cacheChildren;

    public VariableChildren(string name, Func<string> getValue, string variableType, IVariableItem[] children) : base(name, getValue)
    {
        _children = ToDictionary(children);
        GetExpressionValue = () => ChildMap.ToDictionary(i => i.Key, i => (object?)i.Value.GetExpressionValue);
        Attributes = AttributesValue.ReadOnly;
        Type = variableType;
    }

    public VariableChildren(string name, Func<string> getValue, IVariableItem[] children) : this(name, getValue, "", children)
    {
    }

    public VariableChildren(string name, Func<string> getValue, string variableType, Func<IVariableItem[]> childFactory, bool cacheChildren, Action<string>? setValue = null) : base(name, getValue)
    {
        _childFactory = childFactory;
        _cacheChildren = cacheChildren;
        GetExpressionValue = () => ChildMap.ToDictionary(i => i.Key, i => (object?)i.Value.GetExpressionValue);
        // the item itself can be editable, eg a pointer, as well as its children
        SetValue = setValue;
        Attributes = setValue == null ? AttributesValue.ReadOnly : AttributesValue.None;
        Type = variableType;
    }

    private static Dictionary<string, IVariableItem> ToDictionary(IVariableItem[] children)
    {
        // names are unique in a struct or a register list; keep the first if not
        var toReturn = new Dictionary<string, IVariableItem>();
        foreach (var child in children)
            toReturn.TryAdd(child.Name, child);
        return toReturn;
    }

    private Dictionary<string, IVariableItem> ChildMap
    {
        get
        {
            if (_childFactory == null)
                return _children!;

            if (_children == null || !_cacheChildren)
                _children = ToDictionary(_childFactory());

            return _children;
        }
    }

    public override void SetVariable(SetVariableArguments value)
    {
        if (!ChildMap.TryGetValue(value.Name, out var child))
        {
            // an edit of the item itself, when it is in a scope rather than under another item
            if (value.Name == Name)
                SetValue?.Invoke(value.Value);
            return;
        }

        if (child.SetValue != null)
            child.SetValue(value.Value);
    }

    public override Variable GetVariable()
    {
        var count = ChildMap.Count;

        return new Variable()
        {
            Name = Name,
            Type = Type,
            Value = GetValue == null ? "" : ExpressionManager.Stringify(GetValue()),
            PresentationHint = new VariablePresentationHint() { Kind = Kind, Attributes = Attributes },
            MemoryReference = MemoryReference,
            NamedVariables = count,
            // nothing to expand, eg a null pointer
            VariablesReference = count == 0 ? 0 : Id
        };
    }

    public IEnumerable<IVariableItem> Children => ChildMap.Values;
}
