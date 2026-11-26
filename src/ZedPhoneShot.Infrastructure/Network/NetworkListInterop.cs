using System.Runtime.InteropServices;

namespace ZedPhoneShot.Infrastructure.Network;

// The parts of the Windows Network List Manager that are used. Methods must stay in vtable order, so unused
// ones before a used one are declared as placeholders. Late binding cannot be used: it cannot return a GUID.

[ComImport, Guid("DCB00000-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface INetworkListManager
{
    void GetNetworks();
    void GetNetwork();

    [return: MarshalAs(UnmanagedType.Interface)]
    IEnumNetworkConnections GetNetworkConnections();
}

[ComImport, Guid("DCB00006-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IEnumNetworkConnections
{
    void GetNewEnum();

    [PreserveSig]
    int Next(uint count, [MarshalAs(UnmanagedType.Interface)] out INetworkConnection connection, out uint fetched);
}

[ComImport, Guid("DCB00005-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface INetworkConnection
{
    [return: MarshalAs(UnmanagedType.Interface)]
    INetwork GetNetwork();

    void IsConnectedToInternet();
    void IsConnected();
    void GetConnectivity();
    Guid GetConnectionId();
    Guid GetAdapterId();
}

[ComImport, Guid("DCB00002-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface INetwork
{
    void GetName();
    void SetName();
    void GetDescription();
    void SetDescription();
    void GetNetworkId();
    void GetDomainType();
    void GetNetworkConnections();
    void GetTimeCreatedAndConnected();
    void IsConnectedToInternet();
    void IsConnected();
    void GetConnectivity();
    int GetCategory();
}
