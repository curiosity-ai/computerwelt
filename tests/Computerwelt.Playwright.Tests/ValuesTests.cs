using System.Text.Json;
using Computerwelt.Emulation.Python.Runtime;
using Computerwelt.Playwright.Interop;
using Xunit;

namespace Computerwelt.Playwright.Tests;

/// <summary>
/// The conversion between Python values and the page's, driven without a browser: what cannot
/// cross is refused as a Python error, never as a host stack overflow or an unbounded allocation.
/// </summary>
public sealed class ValuesTests
{
    private static PyExceptionType RaisedBy(Action convert) =>
        Assert.Throws<PyRaise>(convert).Exception.ExceptionType;

    [Fact]
    public void A_list_that_holds_itself_is_a_ValueError()
    {
        var list = new PyList();
        list.Items.Add(list);

        Assert.Same(PyExceptionType.ValueError, RaisedBy(() => Values.ToScript(list, "evaluate")));
    }

    [Fact]
    public void A_dict_that_reaches_itself_through_a_list_is_a_ValueError()
    {
        var dictionary = new PyDict();
        dictionary.Set(new PyStr("cookies"), new PyList([new PyTuple([dictionary])]));

        Assert.Same(PyExceptionType.ValueError, RaisedBy(() => Values.ToScript(dictionary, "storage_state")));
    }

    [Fact]
    public void The_same_list_reached_twice_is_a_tree_and_is_sent()
    {
        var shared = new PyList([new PyStr("x")]);
        var outer = new PyList([shared, shared]);

        var sent = Assert.IsType<object?[]>(Values.ToScript(outer, "evaluate"));

        Assert.Equal(2, sent.Length);
        Assert.Equal("x", Assert.IsType<object?[]>(sent[1])[0]);
    }

    [Fact]
    public void A_value_nested_past_the_cap_is_a_ValueError_and_not_a_stack_overflow()
    {
        PyObject value = PyNone.Instance;

        for (var i = 0; i < 100_000; i++)
        {
            value = new PyList([value]);
        }

        Assert.Same(PyExceptionType.ValueError, RaisedBy(() => Values.ToScript(value, "evaluate")));
    }

    [Fact]
    public void A_value_nested_to_the_cap_is_sent()
    {
        PyObject value = PyInt.From(1);

        for (var i = 0; i < Values.MaxDepth; i++)
        {
            value = new PyList([value]);
        }

        Assert.NotNull(Values.ToScript(value, "evaluate"));
    }

    [Fact]
    public void A_returned_value_over_the_transfer_cap_is_refused()
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new string('a', 10_000)));

        Assert.Same(Errors.Error, RaisedBy(() => Values.FromScript(document.RootElement, limit: 1_000)));
        Assert.Equal(10_000, ((PyStr)Values.FromScript(document.RootElement, limit: 100_000)).Value.Length);
    }

    [Fact]
    public void Many_small_returned_values_count_against_the_cap_too()
    {
        using var document = JsonDocument.Parse("[" + string.Join(",", Enumerable.Repeat("[]", 10_000)) + "]");

        Assert.Same(Errors.Error, RaisedBy(() => Values.FromScript(document.RootElement, limit: 10_000)));
    }

    [Fact]
    public void A_returned_value_nested_past_the_cap_is_refused()
    {
        var json = new string('[', Values.MaxReturnDepth + 10) + new string(']', Values.MaxReturnDepth + 10);
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 10_000 });

        Assert.Same(Errors.Error, RaisedBy(() => Values.FromScript(document.RootElement)));
    }

    [Fact]
    public void Json_text_over_the_transfer_cap_is_refused_before_it_is_parsed()
    {
        var text = JsonSerializer.Serialize(new string('b', 5_000));

        Assert.Same(Errors.Error, RaisedBy(() => Values.FromJsonText(text, "json", limit: 1_000)));
        Assert.IsType<PyStr>(Values.FromJsonText(text, "json", limit: 10_000));
    }
}
