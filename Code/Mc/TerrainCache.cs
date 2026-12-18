// 一个地形版本一个缓存。单位帧沿用同一实例，旧版本由最后一个读者释放。
internal sealed class TerrainCache
{
    internal sealed class Grids
    {
        internal readonly float[] Heights;
        internal readonly short[] Water;
        internal readonly McProjection Projection;

        internal Grids(WbFrame frame, McProjection projection)
        {
            Projection = projection;
            Heights = McChunkBody.BuildYGrid(frame.heightsBytes, frame.basesBytes,
                frame.w, frame.h, null);
            Water = McChunkBody.BuildWaterTop(frame.tilesBytes, frame.kinds.ToArray(),
                Heights, frame.w, frame.h, null, projection.Scale);
        }
    }

    private readonly object _gate = new object();
    private Grids _current;

    // 只在连接线程计算。投影参数只允许在没有会话时变更。
    internal Grids Get(WbFrame frame)
    {
        lock (_gate)
        {
            var projection = McProjection.Current;
            if (_current == null || _current.Projection != projection)
                _current = new Grids(frame, projection);
            return _current;
        }
    }
}
