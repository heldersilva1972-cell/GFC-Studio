using GFC.Pos.UI.Services;
using Microsoft.JSInterop;
using System.Text.Json;

namespace GFC.Pos.Terminal.Services;

public class WebPrinterService : IPrinterService
{
    private readonly IJSRuntime _js;

    public WebPrinterService(IJSRuntime js)
    {
        _js = js;
    }

    public async Task<bool> PrintReceiptAsync(string content, bool kickDrawer = false)
    {
        // For Web/PWA, we create a temporary hidden iframe with the content and print it
        await _js.InvokeVoidAsync("eval", $@"
            (function(content) {{
                const iframe = document.createElement('iframe');
                iframe.style.position = 'fixed';
                iframe.style.right = '0';
                iframe.style.bottom = '0';
                iframe.style.width = '0';
                iframe.style.height = '0';
                iframe.style.border = '0';
                iframe.style.visibility = 'hidden';
                document.body.appendChild(iframe);

                const cleanup = () => {{
                    if (iframe.parentNode) {{
                        iframe.parentNode.removeChild(iframe);
                    }}
                }};

                const win = iframe.contentWindow;
                const doc = win.document;
                doc.open();
                doc.write(content);
                doc.close();

                win.addEventListener('afterprint', cleanup, {{ once: true }});

                // Wait for the iframe document to finish layout/paint before opening print preview
                setTimeout(() => {{
                    try {{
                        win.focus();
                        win.print();
                    }} catch {{
                        cleanup();
                    }}
                }}, 100);

                // Fallback cleanup in case afterprint does not fire
                setTimeout(cleanup, 60000);
            }})({JsonSerializer.Serialize(content)})");

        return true;
    }

    public Task<bool> PrintRawDataAsync(byte[] data, global::System.Threading.CancellationToken cancellationToken = default)
    {
        // The Web version (Browser/PWA) does not support direct raw byte transmission to USB 
        // without specialized WebUSB implementations. Returning false for now.
        return Task.FromResult(false);
    }

    public Task<bool> PrintTestAsync()
    {
        return Task.FromResult(false);
    }

    public Task<bool> KickDrawerAsync()
    {
        // Browser cannot kick drawer directly
        return Task.FromResult(false);
    }

    public Task<List<UsbDeviceDto>> GetConnectedDevicesAsync()
    {
        // Browsers require WebUSB API which is not implemented here.
        return Task.FromResult(new List<UsbDeviceDto>());
    }
}
