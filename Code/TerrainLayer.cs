// 只有 Unity 主线程写入。发布后的第一次实际修改才复制整层。
internal sealed class TerrainLayer
{
    private byte[] _data;
    private bool _published;

    internal TerrainLayer(int cells) { _data = new byte[cells]; }

    internal byte this[int index]
    {
        get { return _data[index]; }
        set
        {
            if (_data[index] == value) return;
            if (_published)
            {
                _data = (byte[])_data.Clone();
                _published = false;
            }
            _data[index] = value;
        }
    }

    internal byte[] Publish()
    {
        _published = true;
        return _data;
    }
}
