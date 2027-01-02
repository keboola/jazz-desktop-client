using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using JazzCapture.Interop;
using JazzCaptureCore;
using JazzCaptureCore.Screen;

namespace JazzCapture.Capture;

/// <summary>
/// Finds password fields in one captured window on a dedicated STA worker.
/// </summary>
/// <remarks>
/// The click resolver uses a 300 ms budget and one STA thread. A subtree password search can take
/// longer than that, and an abandoned search must not delay click or focus resolution. This locator
/// therefore owns its own UI Automation client, its own STA thread, and a budget that fits inside
/// the two-second screenshot deadline.
/// </remarks>
public sealed class UiaPasswordFieldLocator : IPasswordFieldLocator, IDisposable
{
    /// <summary>Longest the screenshot path waits for one password-field search.</summary>
    public static readonly TimeSpan DefaultBudget = TimeSpan.FromMilliseconds(1500);

    private readonly TimeSpan _timeout;
    private readonly BlockingCollection<WorkItem> _work = new();
    private readonly ManualResetEventSlim _ready = new(false);
    private Thread? _thread;
    private IUIAutomation? _automation;
    private IUIAutomationCacheRequest? _cacheRequest;
    private object? _passwordCondition;
    private volatile bool _running;

    /// <summary>Creates the locator. Call <see cref="Start"/> before the first lookup.</summary>
    public UiaPasswordFieldLocator(TimeSpan? timeout = null)
    {
        _timeout = timeout ?? DefaultBudget;
    }

    /// <summary>Starts the STA worker and waits until it has initialized or failed.</summary>
    public void Start()
    {
        if (_thread is not null)
        {
            return;
        }

        _running = true;
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "JazzUiaPasswordWorker",
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait();
    }

    /// <inheritdoc />
    public PasswordFieldLookup Find(long windowId)
    {
        PasswordFieldLookup? lookup = Dispatch(() => FindCore(windowId), _timeout);
        return lookup ?? new PasswordFieldLookup.Failed();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_running)
        {
            _work.Dispose();
            _ready.Dispose();
            return;
        }

        _running = false;
        _work.CompleteAdding();
        _thread?.Join(TimeSpan.FromSeconds(2));
        _thread = null;
        _work.Dispose();
        _ready.Dispose();
    }

    private PasswordFieldLookup? Dispatch(Func<PasswordFieldLookup> work, TimeSpan timeout)
    {
        if (!_running || _work.IsAddingCompleted)
        {
            return null;
        }

        var item = new WorkItem(work);
        try
        {
            _work.Add(item);
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        return item.Completion.Wait(timeout) ? item.Result : null;
    }

    private void Run()
    {
        NativeMethods.CoInitializeEx(IntPtr.Zero, NativeMethods.COINIT_APARTMENTTHREADED);
        try
        {
            Initialize();
        }
        catch (Exception)
        {
            // A locator that cannot start reports Failed on every lookup, which drops the frame.
        }
        finally
        {
            _ready.Set();
        }

        try
        {
            foreach (WorkItem item in _work.GetConsumingEnumerable())
            {
                try
                {
                    item.Result = item.Work();
                }
                catch (Exception)
                {
                    item.Result = new PasswordFieldLookup.Failed();
                }
                finally
                {
                    item.Completion.Set();
                }
            }
        }
        catch (InvalidOperationException)
        {
            // CompleteAdding raced with the consumer.
        }

        NativeMethods.CoUninitialize();
    }

    private void Initialize()
    {
        Type type = Type.GetTypeFromCLSID(UiaConstants.CLSID_CUIAutomation8)
            ?? throw new InvalidOperationException("CUIAutomation8 CLSID is not registered.");
        _automation = (IUIAutomation)(Activator.CreateInstance(type)
            ?? throw new InvalidOperationException("Failed to create the UI Automation client."));

        if (_automation.CreateCacheRequest(out IUIAutomationCacheRequest? request) < 0 || request is null)
        {
            throw new InvalidOperationException("Failed to create a UI Automation cache request.");
        }

        request.AddProperty(UiaConstants.UIA_IsPasswordPropertyId);
        request.AddProperty(UiaConstants.UIA_BoundingRectanglePropertyId);
        _cacheRequest = request;

        if (_automation.CreatePropertyCondition(
                UiaConstants.UIA_IsPasswordPropertyId,
                true,
                out object? condition) < 0
            || condition is null)
        {
            throw new InvalidOperationException("Failed to create the IsPassword condition.");
        }

        _passwordCondition = condition;
    }

    private PasswordFieldLookup FindCore(long windowId)
    {
        if (_automation is null || _cacheRequest is null || _passwordCondition is null)
        {
            return new PasswordFieldLookup.Failed();
        }

        var hwnd = (IntPtr)windowId;
        if (hwnd == IntPtr.Zero)
        {
            return new PasswordFieldLookup.Failed();
        }

        if (_automation.ElementFromHandleBuildCache(hwnd, _cacheRequest, out IUIAutomationElement? root) < 0
            || root is null)
        {
            return new PasswordFieldLookup.Failed();
        }

        try
        {
            if (root.FindAllBuildCache(
                    UiaConstants.TreeScope_Subtree,
                    _passwordCondition,
                    _cacheRequest,
                    out IUIAutomationElementArray? found) < 0
                || found is null)
            {
                return new PasswordFieldLookup.Failed();
            }

            try
            {
                if (found.get_Length(out int length) < 0 || length < 0)
                {
                    return new PasswordFieldLookup.Failed();
                }

                var fields = new List<BoundingBox?>(length);
                for (int i = 0; i < length; i++)
                {
                    if (found.GetElement(i, out IUIAutomationElement? element) < 0 || element is null)
                    {
                        return new PasswordFieldLookup.Failed();
                    }

                    try
                    {
                        fields.Add(ReadRectangle(element));
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(element);
                    }
                }

                return new PasswordFieldLookup.Found(fields);
            }
            finally
            {
                Marshal.ReleaseComObject(found);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(root);
        }
    }

    private static BoundingBox? ReadRectangle(IUIAutomationElement element)
    {
        if (element.GetCachedPropertyValue(UiaConstants.UIA_BoundingRectanglePropertyId, out object? value) < 0)
        {
            return null;
        }

        if (value is double[] { Length: 4 } rect)
        {
            return new BoundingBox(rect[0], rect[1], rect[2], rect[3]);
        }

        return null;
    }

    private sealed class WorkItem
    {
        public WorkItem(Func<PasswordFieldLookup> work) => Work = work;

        public Func<PasswordFieldLookup> Work { get; }

        public ManualResetEventSlim Completion { get; } = new(false);

        public PasswordFieldLookup? Result { get; set; }
    }
}
