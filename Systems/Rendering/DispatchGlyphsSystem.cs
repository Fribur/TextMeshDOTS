using TextMeshDOTS.LatiosInterop.Kinemation;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Rendering;
using UnityEngine;
using static Unity.Entities.SystemAPI;
using TextMeshDOTS.HarfBuzz.Rasterizer;

namespace TextMeshDOTS
{
    // Todo: Unity is really unstable with RenderTextures, and using UnityObjectRef with them seems to be especially flaky.
    // So this system remains managed for now.
    [WorldSystemFilter(WorldSystemFilterFlags.Default | WorldSystemFilterFlags.Editor)]
    [UpdateAfter(typeof(UpdateGlyphsRenderersSystem))]
    [CreateAfter(typeof(NativeFontLoaderSystem))]
    [RequireMatchingQueriesForUpdate]
    public unsafe partial class DispatchGlyphsSystem : SystemBase
    {
        bool useSlug;
        GraphicsBufferBroker broker;

        const int kTextureDimension = 4096;
        const int kShelfAlignment   = 16;

        // Todo: Figure out if there are any platform differences to compensate for.
        static readonly bool kComputePixelUploadFlipY  = false;

        static GraphicsBufferBroker.StaticID sGlyphBufferID = GraphicsBufferBroker.ReservePersistentBuffer();
        static GraphicsBufferBroker.StaticID sGlyphUploadID = GraphicsBufferBroker.ReserveUploadPool();
        static GraphicsBufferBroker.StaticID sPixelUploadID = GraphicsBufferBroker.ReserveUploadPool();
        static GraphicsBufferBroker.StaticID sMetaUint3UploadID = GraphicsBufferBroker.ReserveUploadPool();
        static GraphicsBufferBroker.StaticID sMetaUint4UploadID = GraphicsBufferBroker.ReserveUploadPool();

        EntityQuery m_query;

        UnityObjectRef<ComputeShader> m_uploadGlyphsShader;
        UnityObjectRef<ComputeShader> m_copyBytesShader;
        UnityObjectRef<ComputeShader> m_uploadPixelsShader;

        GraphicsBufferBroker.StaticID m_glyphBufferID;
        GraphicsBufferBroker.StaticID m_glyphUploadID;
        GraphicsBufferBroker.StaticID m_pixelUploadID;
        GraphicsBufferBroker.StaticID m_metaUint3UploadID;
        GraphicsBufferBroker.StaticID m_metaUint4UploadID;

        TextureAtlasArray<byte>    m_sdf8Array;
        TextureAtlasArray<ushort>  m_sdf16Array;
        TextureAtlasArray<Color32> m_bitmapArray;

        DrawDelegates  m_drawDelegates;

        // Shader bindings
        int _src;
        int _dst;
        int _startOffset;
        int _meta;
        int _flipOffset;

        int _tmdSdf8;
        int _tmdSdf16;
        int _tmdBitmap;
        int _tmdGlyphs;

        AtlasTable    m_atlasToDestroy;
        GlyphGpuTable m_glyphGpuTableToDestroy;

        protected override void OnCreate()
        {
            useSlug = SystemAPI.GetSingleton<FontTable>().useSlug;
            if (useSlug)
            {
                Enabled = false;
                return;
            }

            ref var state = ref CheckedStateRef;

            m_query = QueryBuilder().WithAll<MaterialMeshInfo>().WithAllRW<GpuState>().WithPresent<PreviousRenderGlyph>().WithPresentRW<ResidentRange>().Build();

            broker = new GraphicsBufferBroker(Allocator.Persistent);           
           
            m_metaUint3UploadID = sMetaUint3UploadID;
            broker.InitializeUploadPool(sMetaUint3UploadID, 4, GraphicsBuffer.Target.Raw);
            m_metaUint4UploadID = sMetaUint4UploadID;
            broker.InitializeUploadPool(sMetaUint4UploadID, 4, GraphicsBuffer.Target.Raw);

            m_uploadGlyphsShader = Resources.Load<ComputeShader>("UploadGlyphs");
            m_copyBytesShader    = Resources.Load<ComputeShader>("CopyBytes");
            m_uploadPixelsShader = Resources.Load<ComputeShader>("UploadPixels");
            m_pixelUploadID = sPixelUploadID;
            broker.InitializeUploadPool(m_pixelUploadID, 4, GraphicsBuffer.Target.Raw);

            m_glyphBufferID = sGlyphBufferID;
            broker.InitializePersistentBuffer(m_glyphBufferID, 1024 * 16 * 128, 4, GraphicsBuffer.Target.Raw, m_copyBytesShader);
            m_glyphUploadID = sGlyphUploadID;
            broker.InitializeUploadPool(m_glyphUploadID, 4, GraphicsBuffer.Target.Raw);

            _src         = Shader.PropertyToID("_src");
            _dst         = Shader.PropertyToID("_dst");
            _startOffset = Shader.PropertyToID("_startOffset");
            _meta        = Shader.PropertyToID("_meta");
            _flipOffset  = Shader.PropertyToID("_flipOffset");

            _tmdSdf8   = Shader.PropertyToID("_tmdSdf8");
            _tmdSdf16  = Shader.PropertyToID("_tmdSdf16");
            _tmdBitmap = Shader.PropertyToID("_tmdBitmap");
            _tmdGlyphs = Shader.PropertyToID("_tmdGlyphs");
            var dummyBuffer = broker.GetPersistentBufferNoResize(m_glyphBufferID);
            GraphicsUnmanaged.SetGlobalBuffer(_tmdGlyphs, dummyBuffer);  // fix unbound _tmdGlyphs buffer issue

            var initialAtlasArraySize = 1;  // RenderTexture supports array size 1
            m_sdf8Array   = new TextureAtlasArray<byte>(_tmdSdf8, kTextureDimension, initialAtlasArraySize, RenderTextureFormat.R8, false, true);
            m_sdf16Array  = new TextureAtlasArray<ushort>(_tmdSdf16, kTextureDimension, initialAtlasArraySize, RenderTextureFormat.R16, false, true);
            m_bitmapArray = new TextureAtlasArray<Color32>(_tmdBitmap, kTextureDimension, initialAtlasArraySize, RenderTextureFormat.BGRA32, true, false); // Shader APIs will swizzle ARGB for us

            m_drawDelegates  = new DrawDelegates(true);

            var atlas        = new AtlasTable(Allocator.Persistent, kTextureDimension, kShelfAlignment);
            m_atlasToDestroy = atlas;
            EntityManager.CreateSingleton(atlas);
            var glyphGpuTable = new GlyphGpuTable
            {
                bufferSize          = new NativeReference<uint>(Allocator.Persistent, NativeArrayOptions.ClearMemory),
                dispatchDynamicGaps = new NativeList<uint2>(Allocator.Persistent),
                residentGaps        = new NativeList<uint2>(Allocator.Persistent),
                //net needed by this system...temporary
                bufferSizeHbGpuAtlas = new NativeReference<uint>(Allocator.Persistent, NativeArrayOptions.ClearMemory),
                hbGpuAtlasGaps = new NativeList<uint2>(Allocator.Persistent),
                hbGpuAtlasGcCandidates = new NativeHashSet<uint>(256, Allocator.Persistent),
            };
            m_glyphGpuTableToDestroy = glyphGpuTable;
            var graphicsEntity = EntityManager.CreateSingleton(glyphGpuTable);
            EntityManager.AddComponentData(graphicsEntity, broker);
            //EntityManager.AddComponentData(graphicsEntity, new GraphicsBufferBrokerDeferredDisposer { broker = broker });
        }

        protected override void OnUpdate()
        {
            broker.Update();
            ref var state     = ref CheckedStateRef;
            var     collected = Collect(ref state);
            state.CompleteDependency();
            var written = Write(ref state, ref collected);
            state.CompleteDependency();
            Dispatch(ref state, ref written);
        }

        protected override void OnDestroy()
        {
            if(useSlug)
                return;

            broker.Dispose();

            ref var state = ref CheckedStateRef;

            GraphicsBuffer b = null;
            Shader.SetGlobalBuffer(_tmdGlyphs, b);
            Texture2DArray t = null;
            Shader.SetGlobalTexture(_tmdSdf8,   t);
            Shader.SetGlobalTexture(_tmdSdf16,  t);
            Shader.SetGlobalTexture(_tmdBitmap, t);

            m_sdf8Array.Dispose();
            m_sdf16Array.Dispose();
            m_bitmapArray.Dispose();

            m_drawDelegates.Dispose();

            m_atlasToDestroy.TryDispose(default);
            m_glyphGpuTableToDestroy.TryDispose(default);           
        }

        public CollectState Collect(ref SystemState state)
        {
            var glyphTable    = SystemAPI.GetSingletonRW<GlyphTable>().ValueRW;
            var glyphGpuTable = SystemAPI.GetSingletonRW<GlyphGpuTable>().ValueRW;
            var atlasTable    = SystemAPI.GetSingletonRW<AtlasTable>().ValueRW;

            var addToAtlasSet = new NativeParallelHashSet<uint>(1, state.WorldUpdateAllocator);
            var allocateJh                  = new AllocateJob
            {
                glyphTable                  = glyphTable,
                addToAtlasSet               = addToAtlasSet,
            }.Schedule(state.Dependency);

            var chunkCount                = m_query.CalculateChunkCountWithoutFiltering();
            var renderGlyphCapturesStream = new NativeStream(chunkCount, state.WorldUpdateAllocator);
            var captureJh                 = new CaptureRenderGlyphsJob
            {
                addToAtlasSet               = addToAtlasSet.AsParallelWriter(),
                glyphTable                  = glyphTable,
                gpuStateHandle              = GetComponentTypeHandle<GpuState>(false),
                renderGlyphCapturesStream   = renderGlyphCapturesStream.AsWriter(),
                renderGlyphHandle           = GetBufferTypeHandle<PreviousRenderGlyph>(true),
                residentRangeHandle         = GetComponentTypeHandle<ResidentRange>(false),
                textShaderIndexHandle       = GetComponentTypeHandle<TextShaderIndex>(false),
            }.ScheduleParallel(m_query, allocateJh);

            var captures = new NativeList<RenderGlyphCapture>(state.WorldUpdateAllocator);
            var assignJh = new AssignShaderIndicesJob
            {
                captures                  = captures,
                glyphGpuTable             = glyphGpuTable,
                renderGlyphCapturesStream = renderGlyphCapturesStream
            }.Schedule(captureJh);

            var addToAtlas  = new NativeList<uint>(state.WorldUpdateAllocator);
            var atlasDirtyIDs             = new NativeList<uint>(state.WorldUpdateAllocator);
            var pixelUploadOffsetsInBytes = new NativeList<int>(state.WorldUpdateAllocator);
            var pixelBytesCount           = new NativeReference<int>(state.WorldUpdateAllocator);
            var atlasJh                   = new AllocateGlyphsInAtlasJob
            {
                atlasDirtyIDs               = atlasDirtyIDs,
                atlasTable                  = atlasTable,
                addToAtlas                  = addToAtlas,
                addToAtlasSet               = addToAtlasSet,
                glyphTable                  = glyphTable,
                pixelUploadOffsetsInBytes   = pixelUploadOffsetsInBytes,
                pixelBytesCount             = pixelBytesCount,
                enableAtlasGC               = true
            }.Schedule(captureJh);

            state.Dependency = JobHandle.CombineDependencies(assignJh, atlasJh);

            return new CollectState
            {
                atlasDirtyIDs             = atlasDirtyIDs,
                addToAtlas                = addToAtlas,
                glyphsToUpload            = captures,
                pixelUploadOffsetsInBytes = pixelUploadOffsetsInBytes,
                pixelBytesCount           = pixelBytesCount,
            };
        }

        public WriteState Write(ref SystemState state, ref CollectState collected)
        {
            WriteState writeState = default;

            bool hasGlyphsToUpload     = !collected.glyphsToUpload.IsEmpty;
            bool hasGlyphsToAddToAtlas = !collected.addToAtlas.IsEmpty;

            if (!hasGlyphsToUpload && !hasGlyphsToAddToAtlas)
                return writeState;

            var glyphTable = SystemAPI.GetSingleton<GlyphTable>();
            var fontTable  = SystemAPI.GetSingleton<FontTable>();
            var broker = SystemAPI.GetSingleton<GraphicsBufferBroker>();
            writeState.broker = broker;

            var rasterizeJh    = state.Dependency;
            var uploadGlyphsJh = rasterizeJh;

            if (hasGlyphsToAddToAtlas)
            {
                // atlasDirtyIDs are sorted, so extracting the upper 2 bit (encoding the GlyphEntryIDFlags enum) sorts atlas by type
                int dirtySdf8Count;
                for (dirtySdf8Count = 0; dirtySdf8Count < collected.atlasDirtyIDs.Length; dirtySdf8Count++)
                {
                    var dirtyId = collected.atlasDirtyIDs[dirtySdf8Count];
                    var glyphEntryIDFlags = GlyphTable.DecodeGlyphEntryIDFlags(dirtyId);
                    if (glyphEntryIDFlags >= GlyphEntryIDFlags.SDF16BigSize)
                        break;
                }
                int dirtySdf16Count;
                for (dirtySdf16Count = dirtySdf8Count; dirtySdf16Count < collected.atlasDirtyIDs.Length; dirtySdf16Count++)
                {
                    var dirtyId = collected.atlasDirtyIDs[dirtySdf16Count];
                    var glyphEntryIDFlags = GlyphTable.DecodeGlyphEntryIDFlags(dirtyId);
                    if (glyphEntryIDFlags >= GlyphEntryIDFlags.Bitmap8888)
                        break;
                }
                dirtySdf16Count      -= dirtySdf8Count;
                var dirtyBitmapCount  = collected.atlasDirtyIDs.Length - dirtySdf8Count - dirtySdf16Count;

                if (dirtySdf8Count > 0)
                {
                    m_sdf8Array.ReportDirtyIndices(collected.atlasDirtyIDs.AsArray().GetSubArray(0, dirtySdf8Count).AsSpan());
                    writeState.isSdf8Dirty = true;
                }
                if (dirtySdf16Count > 0)
                {
                    m_sdf16Array.ReportDirtyIndices(collected.atlasDirtyIDs.AsArray().GetSubArray(dirtySdf8Count, dirtySdf16Count).AsSpan());
                    writeState.isSdf16Dirty = true;
                }
                if (dirtyBitmapCount > 0)
                {
                    m_bitmapArray.ReportDirtyIndices(collected.atlasDirtyIDs.AsArray().GetSubArray(dirtySdf8Count + dirtySdf16Count, dirtyBitmapCount).AsSpan());
                    writeState.isBitmapDirty = true;
                }

                // m_pixelUploadID is a Raw pool: Raw elements are always 4 bytes, so bytes / 4 gives the element count
                var uploadBuffer = broker.GetUploadBuffer(m_pixelUploadID, (uint)collected.pixelBytesCount.Value / 4);
                var uploadArray = uploadBuffer.LockBufferForWrite<byte>(0, collected.pixelBytesCount.Value);
                var uploadMetaBuffer = broker.GetUploadBuffer(m_metaUint4UploadID, (uint)collected.addToAtlas.Length * ((uint)UnsafeUtility.SizeOf<uint4>() / 4));
                var uploadMetaArray = uploadMetaBuffer.LockBufferForWrite<uint4>(0, collected.addToAtlas.Length);

                rasterizeJh = new RasterizeJob
                {
                    drawDelegates             = m_drawDelegates,
                    fontTable                 = fontTable,
                    glyphEntryIDsToRasterize  = collected.addToAtlas.AsArray(),
                    glyphTable                = glyphTable,
                    pixelUploadOffsetsInBytes = collected.pixelUploadOffsetsInBytes.AsArray(),
                    uploadBuffer              = uploadArray,
                    uploadMetaBuffer          = uploadMetaArray,
                    atomicPrioritizer         = new NativeReference<int>(0, state.WorldUpdateAllocator),
                }.ScheduleParallel(collected.addToAtlas.Length, 1, rasterizeJh);

                writeState.pixelUploadBuffer               = uploadBuffer;
                writeState.pixelUploadBufferWriteCount     = collected.pixelBytesCount.Value;
                writeState.pixelUploadMetaBuffer           = uploadMetaBuffer;
                writeState.pixelUploadMetaBufferWriteCount = collected.addToAtlas.Length;
            }
            if (hasGlyphsToUpload)
            {
                var lastCapture = collected.glyphsToUpload[^1];
                var glyphCount = lastCapture.writeStart + lastCapture.glyphCount;
                var uploadBuffer = broker.GetUploadBuffer(m_glyphUploadID, (uint)(glyphCount * UnsafeUtility.SizeOf<RenderGlyph>() / 4));
                var uploadArray = uploadBuffer.LockBufferForWrite<RenderGlyph>(0, glyphCount);
                var captureCount = collected.glyphsToUpload.Length;
                var uploadMetaBuffer = broker.GetUploadBuffer(m_metaUint3UploadID, (uint)captureCount * ((uint)UnsafeUtility.SizeOf<uint3>() / 4));
                var uploadMetaArray = uploadMetaBuffer.LockBufferForWrite<uint3>(0, captureCount);

                uploadGlyphsJh = new WriteRenderGlyphsToGpuJob
                {
                    captures        = collected.glyphsToUpload.AsArray(),
                    uploadArray     = uploadArray,
                    uploadMetaArray = uploadMetaArray,
                    glyphTable      = glyphTable
                }.ScheduleParallel(collected.glyphsToUpload.Length, 8, uploadGlyphsJh);

                writeState.glyphUploadBuffer               = uploadBuffer;
                writeState.glyphUploadBufferWriteCount     = glyphCount;
                writeState.glyphUploadMetaBuffer           = uploadMetaBuffer;
                writeState.glyphUploadMetaBufferWriteCount = captureCount;
            }

            state.Dependency = JobHandle.CombineDependencies(rasterizeJh, uploadGlyphsJh);
            return writeState;
        }

        public void Dispatch(ref SystemState state, ref WriteState written)
        {
            if (written.isSdf8Dirty || written.isSdf16Dirty || written.isBitmapDirty)
            {
                written.pixelUploadBuffer.UnlockBufferAfterWrite<byte>(written.pixelUploadBufferWriteCount);
                written.pixelUploadMetaBuffer.UnlockBufferAfterWrite<uint4>(written.pixelUploadMetaBufferWriteCount);

                var shader = m_uploadPixelsShader.Value;
                shader.SetTexture(0, _tmdSdf8,   m_sdf8Array.GetRenderTextureForUpload());
                shader.SetTexture(0, _tmdSdf16,  m_sdf16Array.GetRenderTextureForUpload());
                shader.SetTexture(0, _tmdBitmap, m_bitmapArray.GetRenderTextureForUpload());
                m_uploadPixelsShader.SetBuffer(0, _src, written.pixelUploadBuffer);
                m_uploadPixelsShader.SetBuffer(0, _meta, written.pixelUploadMetaBuffer);
                shader.SetInt(_flipOffset, math.select(0, kTextureDimension - 1, kComputePixelUploadFlipY));
                for (uint dispatchesRemaining = (uint)written.pixelUploadMetaBufferWriteCount, offset = 0; dispatchesRemaining > 0;)
                {
                    uint dispatchCount = math.min(dispatchesRemaining, 65535);
                    shader.SetInt(_startOffset, (int)offset);
                    shader.Dispatch(0, (int)dispatchCount, 1, 1);
                    offset              += dispatchCount;
                    dispatchesRemaining -= dispatchCount;
                }
            }

            if (written.isSdf8Dirty)
                m_sdf8Array.ApplyChanges();
            if (written.isSdf16Dirty)
                m_sdf16Array.ApplyChanges();
            if (written.isBitmapDirty)
                m_bitmapArray.ApplyChanges();

            if (written.glyphUploadBufferWriteCount > 0)
            {
                var glyphGpuTable = SystemAPI.GetSingleton<GlyphGpuTable>();

                written.glyphUploadMetaBuffer.UnlockBufferAfterWrite<uint3>(written.glyphUploadMetaBufferWriteCount);
                written.glyphUploadBuffer.UnlockBufferAfterWrite<RenderGlyph>(written.glyphUploadBufferWriteCount);

                var persistentBuffer = written.broker.GetPersistentBuffer(m_glyphBufferID, glyphGpuTable.bufferSize.Value * (uint)(UnsafeUtility.SizeOf<RenderGlyph>() / 4));
                m_uploadGlyphsShader.SetBuffer(0, _dst, persistentBuffer);
                m_uploadGlyphsShader.SetBuffer(0, _src, written.glyphUploadBuffer);
                m_uploadGlyphsShader.SetBuffer(0, _meta, written.glyphUploadMetaBuffer);

                for (uint dispatchesRemaining = (uint)written.glyphUploadMetaBufferWriteCount, offset = 0; dispatchesRemaining > 0;)
                {
                    uint dispatchCount = math.min(dispatchesRemaining, 65535);
                    m_uploadGlyphsShader.SetInt(_startOffset, (int)offset);
                    m_uploadGlyphsShader.Dispatch(0, (int)dispatchCount, 1, 1);
                    offset              += dispatchCount;
                    dispatchesRemaining -= dispatchCount;
                }

                GraphicsUnmanaged.SetGlobalBuffer(_tmdGlyphs, persistentBuffer);
            }
        }

        public struct CollectState
        {
            internal NativeList<RenderGlyphCapture> glyphsToUpload;
            internal NativeList<uint>               addToAtlas;
            internal NativeList<uint>               atlasDirtyIDs;
            internal NativeList<int>                pixelUploadOffsetsInBytes;
            internal NativeReference<int>           pixelBytesCount;
        }

        public struct WriteState
        {
            internal GraphicsBufferBroker broker;
            internal bool isSdf8Dirty;
            internal bool isSdf16Dirty;
            internal bool isBitmapDirty;

            internal GraphicsBufferUnmanaged glyphUploadBuffer;
            internal GraphicsBufferUnmanaged glyphUploadMetaBuffer;
            internal int            glyphUploadBufferWriteCount;
            internal int            glyphUploadMetaBufferWriteCount;

            internal GraphicsBufferUnmanaged pixelUploadBuffer;
            internal GraphicsBufferUnmanaged pixelUploadMetaBuffer;
            internal int            pixelUploadBufferWriteCount;
            internal int            pixelUploadMetaBufferWriteCount;
        }

        internal struct RenderGlyphCapture
        {
            public TextShaderIndex* textShaderIndexPtr;
            public ResidentRange*   residentRangePtr;
            public RenderGlyph*     glyphBuffer;
            public int              glyphCount;
            public bool             makeResident;
            public int              writeStart;
            public int              gpuStart;
        }
        partial struct GraphicsBufferBrokerDeferredDisposer : IComponentData
        {
            public GraphicsBufferBroker broker;

            public void Dispose() => broker.Dispose();
        }
    }
}

