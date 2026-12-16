using System.Collections.Generic;
using System.Text;

/// <summary>
/// A UI tree shaped like a WinAppDriver page source for a business app (toolbar, form, grid), with every attribute
/// WinAppDriver writes, so sizes and token counts in tests are realistic.
/// </summary>
public static class UiTreeFixture
{
    public sealed class Options
    {
        public string SaveId = "btnSave";
        public bool SaveEnabled = true;
        public bool SaveOffscreen;
        public bool DuplicateSave;
        public string? Dialog;
        public int GridRows = 30;
    }

    public static string Build(Options? o = null)
    {
        o ??= new Options();
        var sb = new StringBuilder();
        var rid = 0;
        void Open(string tag, string? name, string? id, string cls, int x, int y, int w, int h, bool enabled = true, bool offscreen = false, bool focus = false)
        {
            rid++;
            sb.Append('<').Append(tag)
              .Append(" AcceleratorKey=\"\" AccessKey=\"\" AutomationId=\"").Append(id ?? "").Append('"')
              .Append(" ClassName=\"").Append(cls).Append("\" FrameworkId=\"WPF\" HasKeyboardFocus=\"").Append(focus ? "True" : "False")
              .Append("\" HelpText=\"\" IsContentElement=\"True\" IsControlElement=\"True\" IsEnabled=\"").Append(enabled ? "True" : "False")
              .Append("\" IsKeyboardFocusable=\"True\" IsOffscreen=\"").Append(offscreen ? "True" : "False")
              .Append("\" IsPassword=\"False\" IsRequiredForForm=\"False\" ItemStatus=\"\" ItemType=\"\" LocalizedControlType=\"")
              .Append(tag.ToLowerInvariant()).Append("\" Name=\"").Append(name ?? "").Append("\" Orientation=\"None\" ProcessId=\"8124\" RuntimeId=\"42.")
              .Append(rid).Append("\" x=\"").Append(x).Append("\" y=\"").Append(y).Append("\" width=\"").Append(w).Append("\" height=\"").Append(h).Append("\">");
        }
        void Close(string tag) => sb.Append("</").Append(tag).Append('>');
        void Leaf(string tag, string? name, string? id, string cls, int x, int y, int w, int h, bool enabled = true, bool offscreen = false, bool focus = false)
        { Open(tag, name, id, cls, x, y, w, h, enabled, offscreen, focus); Close(tag); }

        Open("Window", "Orders - Contoso", "OrdersWindow", "Window", 0, 0, 1600, 900);
        Open("TitleBar", null, null, "", 0, 0, 1600, 30);
        foreach (var b in new[] { "Minimize", "Maximize", "Close" }) Leaf("Button", b, b, "", 1500, 0, 30, 30);
        Close("TitleBar");
        Open("MenuBar", null, "mainMenu", "Menu", 0, 30, 1600, 24);
        foreach (var m in new[] { "File", "Edit", "View", "Orders", "Tools", "Help" }) Leaf("MenuItem", m, "menu" + m, "MenuItem", 0, 30, 50, 24);
        Close("MenuBar");
        Open("ToolBar", null, "toolbar", "ToolBar", 0, 54, 1600, 40);
        Leaf("Button", "New", "btnNew", "Button", 0, 54, 60, 40);
        Leaf("Button", "Open", "btnOpen", "Button", 60, 54, 60, 40);
        Leaf("Button", "Save", o.SaveId, "Button", 120, 54, 60, 40, o.SaveEnabled, o.SaveOffscreen);
        if (o.DuplicateSave) Leaf("Button", "Save", o.SaveId, "Button", 900, 54, 60, 40);
        foreach (var b in new[] { "Delete", "Print", "Refresh", "Export" }) Leaf("Button", b, "btn" + b, "Button", 200, 54, 60, 40);
        Close("ToolBar");
        Open("Tab", null, "tabs", "TabControl", 0, 94, 1600, 780);
        foreach (var t in new[] { "General", "Lines", "History" }) Leaf("TabItem", t, "tab" + t, "TabItem", 0, 94, 80, 24);
        Open("Pane", null, "generalPage", "Grid", 0, 118, 1600, 300);
        foreach (var f in new[] { "Customer", "Order number", "Order date", "Delivery date", "Status", "Warehouse", "Carrier", "Reference",
                     "Contact", "Phone", "Email", "Street", "City", "Postal code", "Country", "Currency", "Payment terms", "Discount", "Notes", "Sales rep" })
        {
            Leaf("Text", f, null, "TextBlock", 10, 120, 120, 20);
            Leaf("Edit", null, "txt" + f.Replace(" ", ""), "TextBox", 140, 120, 300, 22, focus: f == "Notes");
        }
        Close("Pane");
        Open("DataGrid", null, "linesGrid", "DataGrid", 0, 420, 1600, 440);
        Open("Header", null, null, "DataGridColumnHeadersPresenter", 0, 420, 1600, 24);
        foreach (var c in new[] { "Item", "Description", "Quantity", "Price", "Total" }) Leaf("HeaderItem", c, null, "DataGridColumnHeader", 0, 420, 200, 24);
        Close("Header");
        for (var r = 0; r < o.GridRows; r++)
        {
            Open("DataItem", "Row " + (r + 1), null, "DataGridRow", 0, 444 + r * 24, 1600, 24, offscreen: r > 16);
            foreach (var c in new[] { "ITM-" + (1000 + r), "Widget " + r, (r % 7 + 1).ToString(), "9.90", "19.80" })
                Leaf("Custom", c, null, "DataGridCell", 0, 444 + r * 24, 200, 24, offscreen: r > 16);
            Close("DataItem");
        }
        Close("DataGrid");
        Close("Tab");
        Open("StatusBar", null, "status", "StatusBar", 0, 874, 1600, 26);
        foreach (var s in new[] { "Ready", "User: tester", "Server: test-01" }) Leaf("Text", s, null, "TextBlock", 0, 874, 200, 26);
        Close("StatusBar");
        if (o.Dialog != null)
            sb.Append("<ProcessWindow Name=\"").Append(o.Dialog).Append("\" ClassName=\"#32770\" NativeWindowHandle=\"0x1A2B\" x=\"600\" y=\"300\" width=\"400\" height=\"200\"></ProcessWindow>");
        Close("Window");
        return sb.ToString();
    }

    /// <summary>A WinAppDriver-style exception text: what Appium .NET puts in Exception.ToString().</summary>
    public const string NotFoundDetail =
        "OpenQA.Selenium.NoSuchElementException: An element could not be located on the page using the given search parameters.\n" +
        "   at OpenQA.Selenium.WebDriver.UnpackAndThrowOnError(Response errorResponse, String commandToExecute)\n" +
        "   at OpenQA.Selenium.WebDriver.ExecuteAsync(String driverCommandToExecute, Dictionary`2 parameters)\n" +
        "   at OpenQA.Selenium.WebDriver.Execute(String driverCommandToExecute, Dictionary`2 parameters)\n" +
        "   at OpenQA.Selenium.WebDriver.FindElement(String mechanism, String value)\n" +
        "   at OpenQA.Selenium.Appium.AppiumDriver`1.FindElement(String by, String value)\n" +
        "   at OpenQA.Selenium.Appium.MobileBy.FindElement(ISearchContext context)\n" +
        "   at OpenQA.Selenium.WebDriver.FindElement(By by)\n" +
        "   at Contoso.Tests.Pages.OrderPage.<Save>b__12_0() in C:\\src\\Contoso.Tests\\Pages\\OrderPage.cs:line 45\n" +
        "   at WinTrace.TraceRecorder.Step(String name, String target, Action action)\n" +
        "   at Contoso.Tests.Pages.OrderPage.Save() in C:\\src\\Contoso.Tests\\Pages\\OrderPage.cs:line 45\n" +
        "   at Contoso.Tests.Orders.EditOrderTests.Edit_lines_and_save() in C:\\src\\Contoso.Tests\\Orders\\EditOrderTests.cs:line 31\n" +
        "   at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)\n" +
        "   at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)";

    public static IEnumerable<(string Group, string Name, string Target)> HappySteps()
    {
        yield return ("Login", "type", "By.AccessibilityId: txtUser");
        yield return ("Login", "type", "By.AccessibilityId: txtPassword");
        yield return ("Login", "click", "By.AccessibilityId: btnLogin");
        yield return ("Open order", "click", "By.AccessibilityId: menuOrders");
        yield return ("Open order", "click", "By.Name: Open order");
        yield return ("Open order", "type", "By.AccessibilityId: txtOrdernumber");
        yield return ("Open order", "click", "By.AccessibilityId: btnOpen");
        for (var i = 0; i < 12; i++)
        {
            yield return ("Edit lines", "click", $"By.Name: Row {i + 1}");
            yield return ("Edit lines", "type", "By.AccessibilityId: txtQuantity");
        }
        yield return ("Edit lines", "type", "By.AccessibilityId: txtNotes");
    }
}
