using Avalonia.Media.Imaging;

namespace Moko.Desktop.Services;

public interface IBitmapFileSaver
{
    void Save(Bitmap bitmap, string path);
}

public sealed class SkiaBitmapFileSaver : IBitmapFileSaver
{
    public void Save(Bitmap bitmap, string path) => bitmap.Save(path);
}
