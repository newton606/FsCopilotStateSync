namespace FsCopilot.Connection;

public interface ISimClient
{
    IObservable<string> Aircraft { get; }
    IObservable<Interact> Interactions { get; }

    IDisposable Register<T>() where T : unmanaged;
    IObservable<T> Stream<T>() where T : struct;
    IObservable<T> StreamClientData<T>(string areaName) where T : struct;
    IObservable<int> StreamMaskedAxis(string eventName);
    IObservable<object> Stream(string name, string sUnits);

    void Set<T>(T def) where T : unmanaged;
    void Set(Interact interact);
    void Set(string name, string? sUnits, object[] values);
    void TransmitAxis(string eventName, int value16k);
    void LoadFlightPlan(string filePath);
    void SetControl(BehaviorControl value);
    void Execute(string expression);
}
