using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace AutoGameApprication
{
    /// <summary>
    /// DirectShowに登録されている映像入力デバイス（キャプチャボード・Webカメラなど）の一覧。
    /// Index は OpenCV の VideoCapture(index, VideoCaptureAPIs.DSHOW) に渡す番号と同じ並び順になる。
    /// </summary>
    public sealed record CaptureDeviceInfo(int Index, string Name, string DevicePath)
    {
        /// <summary>同名デバイスが複数あるときに区別するための表示名。</summary>
        public string DisplayName { get; init; } = Name;

        public override string ToString() => DisplayName;
    }

    public static class CaptureDeviceEnumerator
    {
        private static readonly Guid SystemDeviceEnumClsid = new("62BE5D10-60EB-11D0-BD3B-00A0C911CE86");
        private static readonly Guid VideoInputDeviceCategory = new("860BB310-5D01-11D0-BD3B-00A0C911CE86");
        private static readonly Guid PropertyBagIid = new("55272A00-42CB-11CE-8135-00AA004BB851");

        /// <summary>
        /// 映像入力デバイスを列挙する。デバイスを開かないので、使用中のデバイスがあっても安全に呼び出せる。
        /// </summary>
        public static IReadOnlyList<CaptureDeviceInfo> GetVideoInputDevices()
        {
            var devices = new List<CaptureDeviceInfo>();
            Type? enumType = Type.GetTypeFromCLSID(SystemDeviceEnumClsid);
            if (enumType is null)
            {
                return devices;
            }

            object? enumObject = null;
            IEnumMoniker? enumMoniker = null;
            try
            {
                enumObject = Activator.CreateInstance(enumType);
                if (enumObject is not ICreateDevEnum devEnum)
                {
                    return devices;
                }

                Guid category = VideoInputDeviceCategory;
                int hr = devEnum.CreateClassEnumerator(ref category, out enumMoniker, 0);
                // S_FALSE(1)はデバイスが1つも無い場合。enumMoniker は null になる。
                if (hr != 0 || enumMoniker is null)
                {
                    return devices;
                }

                var monikers = new IMoniker[1];
                int index = 0;
                while (enumMoniker.Next(1, monikers, IntPtr.Zero) == 0)
                {
                    IMoniker moniker = monikers[0];
                    try
                    {
                        string name = ReadProperty(moniker, "FriendlyName") ?? $"不明なデバイス {index}";
                        string devicePath = ReadProperty(moniker, "DevicePath") ?? string.Empty;
                        devices.Add(new CaptureDeviceInfo(index, name, devicePath));
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(moniker);
                    }

                    index++;
                }
            }
            finally
            {
                if (enumMoniker is not null)
                {
                    Marshal.ReleaseComObject(enumMoniker);
                }

                if (enumObject is not null && Marshal.IsComObject(enumObject))
                {
                    Marshal.ReleaseComObject(enumObject);
                }
            }

            return AddDuplicateSuffixes(devices);
        }

        /// <summary>
        /// 保存されたデバイス名からVideoCaptureの番号を決める。
        /// 同名デバイスが複数ある場合は、前回の番号が同名ならそれを優先する。
        /// </summary>
        public static CaptureDeviceInfo? FindByName(
            IReadOnlyList<CaptureDeviceInfo> devices,
            string name,
            int preferredIndex)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return null;
            }

            var matches = devices
                .Where(device => string.Equals(device.Name, name, StringComparison.Ordinal))
                .ToList();
            return matches.FirstOrDefault(device => device.Index == preferredIndex) ?? matches.FirstOrDefault();
        }

        private static IReadOnlyList<CaptureDeviceInfo> AddDuplicateSuffixes(List<CaptureDeviceInfo> devices)
        {
            var result = new List<CaptureDeviceInfo>(devices.Count);
            foreach (CaptureDeviceInfo device in devices)
            {
                int sameNameCount = devices.Count(other => other.Name == device.Name);
                if (sameNameCount <= 1)
                {
                    result.Add(device);
                    continue;
                }

                int ordinal = devices.Take(device.Index).Count(other => other.Name == device.Name) + 1;
                result.Add(device with { DisplayName = $"{device.Name} ({ordinal})" });
            }

            return result;
        }

        private static string? ReadProperty(IMoniker moniker, string propertyName)
        {
            object? bagObject = null;
            try
            {
                Guid iid = PropertyBagIid;
                moniker.BindToStorage(null!, null!, ref iid, out bagObject);
                if (bagObject is not IPropertyBag bag)
                {
                    return null;
                }

                object value = null!;
                int hr = bag.Read(propertyName, ref value, IntPtr.Zero);
                return hr == 0 ? value as string : null;
            }
            catch (COMException)
            {
                return null;
            }
            finally
            {
                if (bagObject is not null && Marshal.IsComObject(bagObject))
                {
                    Marshal.ReleaseComObject(bagObject);
                }
            }
        }

        [ComImport]
        [Guid("29840822-5B84-11D0-BD3B-00A0C911CE86")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ICreateDevEnum
        {
            [PreserveSig]
            int CreateClassEnumerator(
                [In] ref Guid deviceClass,
                [Out] out IEnumMoniker? enumMoniker,
                [In] int flags);
        }

        [ComImport]
        [Guid("55272A00-42CB-11CE-8135-00AA004BB851")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyBag
        {
            [PreserveSig]
            int Read(
                [In, MarshalAs(UnmanagedType.LPWStr)] string propertyName,
                [In, Out, MarshalAs(UnmanagedType.Struct)] ref object value,
                [In] IntPtr errorLog);

            [PreserveSig]
            int Write(
                [In, MarshalAs(UnmanagedType.LPWStr)] string propertyName,
                [In, MarshalAs(UnmanagedType.Struct)] ref object value);
        }
    }
}
