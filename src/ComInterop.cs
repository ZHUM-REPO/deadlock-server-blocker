using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

// Late-bound COM calls through IDispatch, so the app needs no interop assembly or type library.
static class Com
{
    public static object Create(string progId)
    {
        Type type = Type.GetTypeFromProgID(progId, true);
        return Activator.CreateInstance(type);
    }

    public static object Get(object target, string property)
    {
        return target.GetType().InvokeMember(property, BindingFlags.GetProperty, null, target, null);
    }

    // For COM properties that take an argument, e.g. FwPolicy2.FirewallEnabled(profile).
    public static object GetIndexed(object target, string property, object index)
    {
        return target.GetType().InvokeMember(property, BindingFlags.GetProperty, null, target, new[] { index });
    }

    public static void Set(object target, string property, object value)
    {
        target.GetType().InvokeMember(property, BindingFlags.SetProperty, null, target, new[] { value });
    }

    public static object Call(object target, string method, params object[] args)
    {
        return target.GetType().InvokeMember(method, BindingFlags.InvokeMethod, null, target, args);
    }

    public static void Release(object target)
    {
        if (target != null && Marshal.IsComObject(target))
            Marshal.ReleaseComObject(target);
    }

    // Late-bound calls wrap the real error in a TargetInvocationException.
    public static Exception Unwrap(Exception ex)
    {
        while (ex is TargetInvocationException && ex.InnerException != null)
            ex = ex.InnerException;
        return ex;
    }

    // INetFwRules.Item reports a missing rule as HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND). .NET may surface
    // that as a COMException or a FileNotFoundException, so compare the HRESULT rather than the type.
    public static bool IsNotFound(Exception ex)
    {
        return Unwrap(ex).HResult == unchecked((int)0x80070002);
    }

    // Turns COM/reflection errors into one readable line.
    public static string Describe(Exception ex)
    {
        ex = Unwrap(ex);

        if (ex is COMException com)
        {
            if (unchecked((uint)com.ErrorCode) == 0x80070005)
                return "Windows denied access (administrator rights are needed)";
            return com.Message.Trim() + " (0x" + com.ErrorCode.ToString("X8") + ")";
        }
        if (ex is UnauthorizedAccessException)
            return "Windows denied access (administrator rights are needed)";
        return ex.Message;
    }
}

// Runs firewall work on its own STA thread, the apartment the firewall COM objects expect,
// so the window stays responsive while rules are read or written.
static class Sta
{
    public static Task<T> Run<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { done.SetResult(work()); }
            catch (Exception ex) { done.SetException(ex); }
        });
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }
}
