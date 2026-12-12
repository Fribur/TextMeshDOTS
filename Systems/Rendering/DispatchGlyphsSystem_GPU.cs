using TextMeshDOTS.LatiosInterop.Kinemation;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Rendering;
using UnityEngine;
using static Unity.Entities.SystemAPI;
using static TextMeshDOTS.DispatchGlyphsSystem;
using Unity.Jobs.LowLevel.Unsafe;

namespace TextMeshDOTS
{
    /// <summary>
    /// GPU-based glyph rendering system using Harfbuzz's hb-gpu API.
    /// This system encodes glyph outlines directly into GPU blobs using the Slug algorithm,
    /// eliminating the need for CPU rasterization and texture atlases.
    ///
    /// Glyphs are encoded into compact RGBA16I blobs on the CPU and uploaded to a structured buffer.
    /// The GPU decodes and rasterizes glyphs directly in the fragment shader.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.Default | WorldSystemFilterFlags.Editor)]
    [UpdateAfter(typeof(UpdateGlyphsRenderersSystem))]
    [CreateAfter(typeof(NativeFontLoaderSystem))]
    [RequireMatchingQueriesForUpdate]
    public unsafe partial class DispatchGlyphsSystem_GPU : SystemBase
    {
        bool useSlug;
        GraphicsBufferBroker broker;

        static GraphicsBufferBroker.StaticID shbGpuAtlasBufferID = GraphicsBufferBroker.ReservePersistentBuffer();
        static GraphicsBufferBroker.StaticID sHbGpuAtlasUploadID = GraphicsBufferBroker.ReserveUploadPool();
        static GraphicsBufferBroker.StaticID sMetaUint3UploadID = GraphicsBufferBroker.ReserveUploadPool();

        EntityQuery m_query;

        UnityObjectRef<ComputeShader> m_uploadHbGpuAtlasShader;
        UnityObjectRef<ComputeShader> m_uploadGlyphsShader;
        UnityObjectRef<ComputeShader> m_copyBytesShader;

        GraphicsBufferBroker.StaticID m_hbGpuAtlasBufferID;
        GraphicsBufferBroker.StaticID m_hbGpuAtlasUploadID;
        GraphicsBufferBroker.StaticID m_metaUint3UploadID;


        // Shader bindings for GPU blob approach
        int _src;
        int _dst;
        int _startOffset;
        int _meta;

        int _hbGpuAtlas;      // RGBAI16 (4*16=64 bits) for glyph blob data. Use StructuredBuffer<int2> in hlsl (2 * 32 =  64bit)
        int _tmdGlyphs;  // Buffer for glyph index mappings

        GraphicsBufferBroker.StaticID sGlyphIndexBufferID = GraphicsBufferBroker.ReservePersistentBuffer();
        GraphicsBufferBroker.StaticID sGlyphIndexUploadID = GraphicsBufferBroker.ReserveUploadPool();
        GraphicsBufferBroker.StaticID m_glyphIndexBufferID;
        GraphicsBufferBroker.StaticID m_glyphIndexUploadID;

        AtlasTable    m_atlasToDestroy;
        GlyphGpuTable m_glyphGpuTableToDestroy;

        //int m_numThreads;

        protected override void OnCreate()
        {
            useSlug = SystemAPI.GetSingleton<FontTable>().useSlug;
            if (!useSlug)
            {
                Enabled = false;
                return;
            }

            //m_numThreads = JobsUtility.MaxJobThreadCount;
            ref var state = ref CheckedStateRef;

            m_query = QueryBuilder()
                .WithAll<MaterialMeshInfo>()
                .WithAllRW<GpuState>()
                .WithPresent<PreviousRenderGlyph>()
                .WithPresentRW<ResidentRange>()
                .Build();

            broker = new GraphicsBufferBroker(Allocator.Persistent);

            m_metaUint3UploadID = sMetaUint3UploadID;
            broker.InitializeUploadPool(sMetaUint3UploadID, 4, GraphicsBuffer.Target.Raw);

            m_uploadHbGpuAtlasShader  = Resources.Load<ComputeShader>("UploadGlyphBlobs");
            m_uploadGlyphsShader = Resources.Load<ComputeShader>("UploadGlyphs");
            m_copyBytesShader = Resources.Load<ComputeShader>("CopyBytes");

            m_hbGpuAtlasBufferID = shbGpuAtlasBufferID;
            broker.InitializePersistentBuffer(m_hbGpuAtlasBufferID, 1024 * 1024, (uint)UnsafeUtility.SizeOf<int2>(), GraphicsBuffer.Target.Structured, m_copyBytesShader);

            m_hbGpuAtlasUploadID = sHbGpuAtlasUploadID;
            broker.InitializeUploadPool(m_hbGpuAtlasUploadID, (uint)UnsafeUtility.SizeOf<int2>(), GraphicsBuffer.Target.Structured);

            m_glyphIndexBufferID = sGlyphIndexBufferID;
            broker.InitializePersistentBuffer(m_glyphIndexBufferID, 1024 * 16 * 128, 4, GraphicsBuffer.Target.Raw, m_copyBytesShader);
            m_glyphIndexUploadID = sGlyphIndexUploadID;
            broker.InitializeUploadPool(m_glyphIndexUploadID, 4, GraphicsBuffer.Target.Raw);

            _src         = Shader.PropertyToID("_src");
            _dst         = Shader.PropertyToID("_dst");
            _startOffset = Shader.PropertyToID("_startOffset");
            _meta        = Shader.PropertyToID("_meta");

            _hbGpuAtlas    = Shader.PropertyToID("_hbGpuAtlas");
            _tmdGlyphs = Shader.PropertyToID("_tmdGlyphs");

            var dummyBuffer = broker.GetPersistentBufferNoResize(m_hbGpuAtlasBufferID);
            GraphicsUnmanaged.SetGlobalBuffer(_hbGpuAtlas, dummyBuffer);  // fix unbound _tmdGlyphs buffer issue
            dummyBuffer = broker.GetPersistentBufferNoResize(m_glyphIndexBufferID);
            GraphicsUnmanaged.SetGlobalBuffer(_tmdGlyphs, dummyBuffer);  // fix unbound _tmdGlyphs buffer issue

            var atlas = new AtlasTable(Allocator.Persistent, 4096, 16);
            m_atlasToDestroy = atlas;
            EntityManager.CreateSingleton(atlas);

            var glyphGpuTable = new GlyphGpuTable
            {
                bufferSize                  = new NativeReference<uint>(Allocator.Persistent, NativeArrayOptions.ClearMemory),
                dispatchDynamicGaps         = new NativeList<uint2>(Allocator.Persistent),
                residentGaps                = new NativeList<uint2>(Allocator.Persistent),
                bufferSizeHbGpuAtlas        = new NativeReference<uint>(Allocator.Persistent, NativeArrayOptions.ClearMemory),
                hbGpuAtlasGaps            = new NativeList<uint2>(Allocator.Persistent),
                hbGpuAtlasGcCandidates    = new NativeHashSet<uint>(256, Allocator.Persistent),
            };
            m_glyphGpuTableToDestroy = glyphGpuTable;
            var graphicsEntity = EntityManager.CreateSingleton(glyphGpuTable);
            EntityManager.AddComponentData(graphicsEntity, broker);
        }

        protected override void OnUpdate()
        {
            broker.Update();
            ref var state = ref CheckedStateRef;

            var collected = Collect(ref state);
            state.CompleteDependency();            

            var written = Write(ref state, ref collected);
            state.CompleteDependency();            

            Dispatch(ref state, ref written);
        }

        protected override void OnDestroy()
        {
            if(!useSlug)
                return;

            broker.Dispose();

            ref var state = ref CheckedStateRef;

            // Clear global shader bindings
            Shader.SetGlobalBuffer(_hbGpuAtlas, (GraphicsBuffer)null);
            Shader.SetGlobalBuffer(_tmdGlyphs, (GraphicsBuffer)null);

            m_atlasToDestroy.TryDispose(default);
            m_glyphGpuTableToDestroy.TryDispose(default);
        }

        public CollectState Collect(ref SystemState state)
        {
            var glyphTable    = SystemAPI.GetSingletonRW<GlyphTable>().ValueRW;
            var glyphGpuTable = SystemAPI.GetSingletonRW<GlyphGpuTable>().ValueRW;

            var addToAtlasSet = new NativeParallelHashSet<uint>(1, state.WorldUpdateAllocator);
            var allocateJh = new AllocateJob
            {
                glyphTable                  = glyphTable,
                addToAtlasSet    = addToAtlasSet,
            }.Schedule(state.Dependency);

            var chunkCount                = m_query.CalculateChunkCountWithoutFiltering();
            var renderGlyphCapturesStream = new NativeStream(chunkCount, state.WorldUpdateAllocator);
            var captureJh = new CaptureRenderGlyphsJob_GPU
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

            var addToAtlas = new NativeList<uint>(state.WorldUpdateAllocator);            
            var copyJh = new CopyGlyphEntryIDsJob
            {
                addToAtlas                = addToAtlas,
                addToAtlasSet             = addToAtlasSet,
            }.Schedule(captureJh);

            state.Dependency = JobHandle.CombineDependencies(assignJh, copyJh);

            return new CollectState
            {
                addToAtlas            = addToAtlas,
                glyphsToUpload        = captures,
            };
        }

        public WriteState Write(ref SystemState state, ref CollectState collected)
        {
            WriteState writeState = default;

            bool hasGlyphsToUpload = !collected.glyphsToUpload.IsEmpty;
            bool hasGlyphsToEncode = !collected.addToAtlas.IsEmpty;

            if (!hasGlyphsToUpload && !hasGlyphsToEncode)
                return writeState;

            var glyphTable    = SystemAPI.GetSingleton<GlyphTable>();
            var glyphGpuTable = SystemAPI.GetSingleton<GlyphGpuTable>();
            var fontTable     = SystemAPI.GetSingleton<FontTable>();
            var broker        = SystemAPI.GetSingleton<GraphicsBufferBroker>();
            writeState.broker = broker;

            var encodeJh    = state.Dependency;
            var uploadGlyphsJh = encodeJh;

            if (hasGlyphsToEncode)
            {
                // Phase 1: Encode glyphs to temp buffer (single-threaded)
                writeState.encodedBlobsTemp = new NativeList<byte>(collected.addToAtlas.Length * 512, state.WorldUpdateAllocator); //cannot use NativeArray as gpu blobs have unpredictable size (SDF ~2-4k, COLR ~32-64k?)
                writeState.blobMetaTemp = new NativeList<uint3>(collected.addToAtlas.Length, state.WorldUpdateAllocator);
                encodeJh = new EncodeGlyphsToGpuBlobsJob
                {
                    fontTable           = fontTable,
                    glyphEntryIDsToEncode = collected.addToAtlas.AsArray(),
                    glyphTable          = glyphTable,
                    glyphGpuTable       = glyphGpuTable,
                    encodedBlobsTemp    = writeState.encodedBlobsTemp,
                    blobMeta            = writeState.blobMetaTemp,
                }.Schedule(encodeJh);
             }            

            if (hasGlyphsToUpload)
            {
                // uploadGlyphsJh must still wait on encodeJh so blobOffset is set
                var lastCapture = collected.glyphsToUpload[^1];
                var glyphCount = lastCapture.writeStart + lastCapture.glyphCount;
                var uploadBuffer = broker.GetUploadBuffer(m_glyphIndexUploadID, (uint)(glyphCount * UnsafeUtility.SizeOf<RenderGlyph>() / 4));
                var uploadArray = uploadBuffer.LockBufferForWrite<RenderGlyph>(0, glyphCount);
                var captureCount = collected.glyphsToUpload.Length;
                var uploadMetaBuffer = broker.GetUploadBuffer(m_metaUint3UploadID, (uint)captureCount * ((uint)UnsafeUtility.SizeOf<uint3>() / 4));
                var uploadMetaArray = uploadMetaBuffer.LockBufferForWrite<uint3>(0, captureCount);

                // WriteRenderGlyphsToGpuJob_GPU must wait for encoding to complete (blobOffset is set in GlyphTable.Entry)
                uploadGlyphsJh = new WriteRenderGlyphsToGpuJob_GPU
                {
                    captures        = collected.glyphsToUpload.AsArray(),
                    uploadArray     = uploadArray,
                    uploadMetaArray = uploadMetaArray,
                    glyphTable      = glyphTable
                }.ScheduleParallel(collected.glyphsToUpload.Length, 8, encodeJh);

                writeState.glyphUploadBuffer               = uploadBuffer;
                writeState.glyphUploadBufferWriteCount     = glyphCount;
                writeState.glyphUploadMetaBuffer           = uploadMetaBuffer;
                writeState.glyphUploadMetaBufferWriteCount = captureCount;
            }

            state.Dependency = JobHandle.CombineDependencies(encodeJh, uploadGlyphsJh);
            return writeState;
        }

        public void Dispatch(ref SystemState state, ref WriteState written)
        {
            // Upload encoded GPU blobs to persistent buffer
            if (written.encodedBlobsTemp.IsCreated  && written.encodedBlobsTemp.Length > 0)
            {
                // 1. Calculate uploadTexelCount based on the actual encoded bytes, NOT maxDestOffset
                // Pool elements are 8 bytes (StructuredBuffer<int2>); pad the byte count up to a texel boundary
                uint uploadTexelCount = (uint)(written.encodedBlobsTemp.Length + 7) / (uint)UnsafeUtility.SizeOf<int2>();
                var uploadBuffer = written.broker.GetUploadBuffer(m_hbGpuAtlasUploadID, uploadTexelCount);
                var uploadArray = uploadBuffer.LockBufferForWrite<byte>(0, (int)uploadTexelCount * (int)UnsafeUtility.SizeOf<int2>());

                var uploadMetaBuffer = written.broker.GetUploadBuffer(m_metaUint3UploadID, (uint)written.blobMetaTemp.Length * ((uint)UnsafeUtility.SizeOf<uint3>() / 4));
                var uploadMetaArray = uploadMetaBuffer.LockBufferForWrite<uint3>(0, written.blobMetaTemp.Length);

                for (int i = 0; i < written.blobMetaTemp.Length; i++)
                {                    
                    var meta = written.blobMetaTemp[i];
                    UnsafeUtility.MemCpy(
                        (byte*)uploadArray.GetUnsafePtr() + meta.x, 
                        (byte*)written.encodedBlobsTemp.GetUnsafePtr() + meta.x,
                        (int)meta.z
                    );
                    uploadMetaArray[i] = meta;
                }

                // 2. Unlock using the dense length
                uploadBuffer.UnlockBufferAfterWrite<byte>(written.encodedBlobsTemp.Length);
                uploadMetaBuffer.UnlockBufferAfterWrite<uint3>(written.blobMetaTemp.Length);

                // Copy to persistent buffer
                var glyphGpuTable = SystemAPI.GetSingleton<GlyphGpuTable>();
                // bufferSizeHbGpuAtlas is tracked in bytes; _hbGpuAtlas is a Structured buffer whose elements are 8 bytes (HLSL: StructuredBuffer<int2>)
                var persistentHbGpuAtlasBuffer = written.broker.GetPersistentBuffer(m_hbGpuAtlasBufferID, glyphGpuTable.bufferSizeHbGpuAtlas.Value / (uint)UnsafeUtility.SizeOf<int2>());

                m_uploadHbGpuAtlasShader.SetBuffer(0, _dst, persistentHbGpuAtlasBuffer);
                m_uploadHbGpuAtlasShader.SetBuffer(0, _src, uploadBuffer);
                m_uploadHbGpuAtlasShader.SetBuffer(0, _meta, uploadMetaBuffer);

                for (uint dispatchesRemaining = (uint)written.blobMetaTemp.Length, offset = 0; dispatchesRemaining > 0;)
                {
                    uint dispatchCount = math.min(dispatchesRemaining, 65535);
                    m_uploadHbGpuAtlasShader.SetInt(_startOffset, (int)offset);
                    m_uploadHbGpuAtlasShader.Dispatch(0, (int)dispatchCount, 1, 1);
                    offset              += dispatchCount;
                    dispatchesRemaining -= dispatchCount;
                }
                GraphicsUnmanaged.SetGlobalBuffer(_hbGpuAtlas, persistentHbGpuAtlasBuffer);
            }

            //Glyph index upload - runs whenever any text needs uploading,
            //including resident promotions with no new blobs
            if (written.glyphUploadBufferWriteCount > 0)
            {
                var glyphGpuTable = SystemAPI.GetSingleton<GlyphGpuTable>();
                written.glyphUploadMetaBuffer.UnlockBufferAfterWrite<uint3>(written.glyphUploadMetaBufferWriteCount);
                written.glyphUploadBuffer.UnlockBufferAfterWrite<RenderGlyph>(written.glyphUploadBufferWriteCount);

                var persistentGlyphIndexBuffer = written.broker.GetPersistentBuffer(m_glyphIndexBufferID, glyphGpuTable.bufferSize.Value * (uint)(UnsafeUtility.SizeOf<RenderGlyph>() / 4));

                m_uploadGlyphsShader.SetBuffer(0, _dst, persistentGlyphIndexBuffer);
                m_uploadGlyphsShader.SetBuffer(0, _src, written.glyphUploadBuffer);
                m_uploadGlyphsShader.SetBuffer(0, _meta, written.glyphUploadMetaBuffer);

                for (uint dispatchesRemaining = (uint)written.glyphUploadMetaBufferWriteCount, offset = 0; 
                    dispatchesRemaining > 0;)
                {
                    uint dispatchCount = math.min(dispatchesRemaining, 65535);
                    m_uploadGlyphsShader.SetInt(_startOffset, (int)offset);
                    m_uploadGlyphsShader.Dispatch(0, (int)dispatchCount, 1, 1);
                    offset              += dispatchCount;
                    dispatchesRemaining -= dispatchCount;
                }
                GraphicsUnmanaged.SetGlobalBuffer(_tmdGlyphs, persistentGlyphIndexBuffer);
            }
        }       

        public struct CollectState
        {
            internal NativeList<RenderGlyphCapture> glyphsToUpload;
            internal NativeList<uint>               addToAtlas;
        }

        public struct WriteState
        {
            internal GraphicsBufferBroker broker;
            internal GraphicsBufferUnmanaged glyphUploadBuffer;
            internal GraphicsBufferUnmanaged glyphUploadMetaBuffer;
            internal int            glyphUploadBufferWriteCount;
            internal int            glyphUploadMetaBufferWriteCount;

            // Temp buffers for encoded blobs
            internal NativeList<byte> encodedBlobsTemp;
            internal NativeList<uint3> blobMetaTemp;
        }
    }
}
