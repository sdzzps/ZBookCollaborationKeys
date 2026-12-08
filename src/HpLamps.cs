using System;
using System.Runtime.InteropServices;

internal sealed class HpLamps : IDisposable
{
    [ComImport, Guid("233A5811-AB16-4A74-8D08-2D148ABE089C")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICaslCommand
    {
        [PreserveSig]
        int Get([MarshalAs(UnmanagedType.BStr)] string key, [MarshalAs(UnmanagedType.Struct)] out object result);

        [PreserveSig]
        int Set([MarshalAs(UnmanagedType.BStr)] string key, [MarshalAs(UnmanagedType.Struct)] object value);
    }

    private readonly object instance;
    private readonly ICaslCommand command;
    private static readonly string GreenOn = Payload("CallAnswerState", 1);
    private static readonly string GreenOff = Payload("CallAnswerState", 0);
    private static readonly string RedOn = Payload("CallEndDeclineState", 1);
    private static readonly string RedOff = Payload("CallEndDeclineState", 0);
    private static readonly string WhiteOn = Payload("SharePresentState", 1);
    private static readonly string WhiteOff = Payload("SharePresentState", 0);
    private const int CallBlinkFrequency = 2;
    private static readonly string GreenBlink = Payload("CallAnswerState", 3, CallBlinkFrequency);
    private static readonly string RedBlink = Payload("CallEndDeclineState", 3, CallBlinkFrequency);
    private static readonly string RingBlink = Payload("CallAnswerState", 3, 10);
    private static readonly string WhiteBlink = Payload("SharePresentState", 3, CallBlinkFrequency);

    public HpLamps()
    {
        var clsid = new Guid("CA490AE1-8C69-45D5-9533-D4692726F2FB");
        instance = Activator.CreateInstance(Type.GetTypeFromCLSID(clsid, true));
        try
        {
            command = (ICaslCommand)instance;
        }
        catch
        {
            Marshal.FinalReleaseComObject(instance);
            throw;
        }
    }

    public void Green(bool on)
    {
        Set(on ? GreenOn : GreenOff);
    }

    public void Red(bool on)
    {
        Set(on ? RedOn : RedOff);
    }

    public void White(bool on)
    {
        Set(on ? WhiteOn : WhiteOff);
    }

    public bool TryBlinkCallLamp(bool green, bool ringing)
    {
        return command.Set("LED.State", green ? (ringing ? RingBlink : GreenBlink) : RedBlink) >= 0;
    }

    public bool TryBlinkWhite()
    {
        return command.Set("LED.State", WhiteBlink) >= 0;
    }

    private static string Payload(string selector, int state, int frequency = 10)
    {
        return "<SetLedStateInput xmlns=\"schemas-hp-com.casl\"><Input><Data><" + selector +
            ">true</" + selector + "><LedState>" + state + "</LedState><FrequencyUnit>" + frequency + "</FrequencyUnit>" +
            "</Data></Input></SetLedStateInput>";
    }

    private void Set(string payload)
    {
        Marshal.ThrowExceptionForHR(command.Set("LED.State", payload));
    }

    public void Dispose()
    {
        Marshal.FinalReleaseComObject(instance);
    }
}
