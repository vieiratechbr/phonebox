#include "pch.h"
#include "Undocumented.h"
#include "Tools.h"
#include "EnumNames.h"
#include "MFTools.h"
#include "FrameGenerator.h"
#include "MediaStream.h"
#include "MediaSource.h"
#include <sddl.h>

// ---------------------------------------------------------------- PhoneBox: frames from the PhoneBox agent
// The agent (PhoneCam.cs) writes NV12 frames into "Global\PhoneBoxCamFrames"; this source runs in the Frame Server
// service, which may create Global objects, so it creates the mapping with a DACL that lets the signed-in user write.
// Layout (little endian): magic, version, width, height (uint32 each), sequence (int64, odd while the agent writes),
// readerTick (int64, GetTickCount64 of the last sample asked for: tells the agent an app is watching),
// writerTick (int64, GetTickCount64 of the last frame written), reserved (int64), then width*height*3/2 bytes of NV12.
namespace PhoneBoxFrames
{
	constexpr UINT32 Magic = 0x4D434250; // "PBCM"
	constexpr UINT32 Width = 1920;
	constexpr UINT32 Height = 1080;
	constexpr SIZE_T HeaderBytes = 64;
	constexpr SIZE_T FrameBytes = (SIZE_T)Width * Height * 3 / 2;
	constexpr SIZE_T MapBytes = HeaderBytes + FrameBytes;

	struct Header
	{
		UINT32 magic;
		UINT32 version;
		UINT32 width;
		UINT32 height;
		volatile LONG64 sequence;
		volatile LONG64 readerTick;
		volatile LONG64 writerTick;
		LONG64 reserved;
	};

	static BYTE* volatile _view = nullptr;

	static BYTE* View()
	{
		if (_view)
			return _view;

		SECURITY_ATTRIBUTES sa{};
		sa.nLength = sizeof(sa);
		PSECURITY_DESCRIPTOR sd = nullptr;
		// system, services, admins and signed-in users; low integrity label so a medium integrity agent can write
		if (ConvertStringSecurityDescriptorToSecurityDescriptorW(L"D:(A;;GA;;;SY)(A;;GA;;;LS)(A;;GA;;;NS)(A;;GA;;;BA)(A;;GA;;;AU)S:(ML;;NW;;;LW)",
			SDDL_REVISION_1, &sd, nullptr))
		{
			sa.lpSecurityDescriptor = sd;
		}

		auto map = CreateFileMappingW(INVALID_HANDLE_VALUE, &sa, PAGE_READWRITE, 0, (DWORD)MapBytes, L"Global\\PhoneBoxCamFrames");
		if (!map)
		{
			map = OpenFileMappingW(FILE_MAP_ALL_ACCESS, FALSE, L"Global\\PhoneBoxCamFrames");
		}
		if (sd)
		{
			LocalFree(sd);
		}
		if (!map)
		{
			WINTRACE(L"PhoneBox frames: no mapping (%u)", GetLastError());
			return nullptr;
		}

		auto view = (BYTE*)MapViewOfFile(map, FILE_MAP_ALL_ACCESS, 0, 0, MapBytes);
		if (!view)
		{
			CloseHandle(map);
			return nullptr;
		}

		auto header = (Header*)view;
		if (header->magic != Magic)
		{
			header->version = 1;
			header->width = Width;
			header->height = Height;
			header->magic = Magic;
		}

		// the mapping stays open for the life of the process
		if (InterlockedCompareExchangePointer((PVOID volatile*)&_view, view, nullptr) != nullptr)
		{
			UnmapViewOfFile(view);
			CloseHandle(map);
		}
		return _view;
	}

	static void CopyPlanes(const BYTE* src, BYTE* dst, LONG pitch)
	{
		for (UINT32 y = 0; y < Height; y++)
		{
			CopyMemory(dst + (SIZE_T)y * pitch, src + (SIZE_T)y * Width, Width);
		}
		auto srcUV = src + (SIZE_T)Width * Height;
		auto dstUV = dst + (SIZE_T)pitch * Height;
		for (UINT32 y = 0; y < Height / 2; y++)
		{
			CopyMemory(dstUV + (SIZE_T)y * pitch, srcUV + (SIZE_T)y * Width, Width);
		}
	}

	static void Black(BYTE* dst, LONG pitch)
	{
		for (UINT32 y = 0; y < Height; y++)
		{
			FillMemory(dst + (SIZE_T)y * pitch, Width, 16);
		}
		auto dstUV = dst + (SIZE_T)pitch * Height;
		for (UINT32 y = 0; y < Height / 2; y++)
		{
			FillMemory(dstUV + (SIZE_T)y * pitch, Width, 128);
		}
	}

	// fills one NV12 sample: the agent's latest frame, or black while it sends none
	static HRESULT Fill(BYTE* dst, LONG pitch, DWORD length)
	{
		if (pitch < (LONG)Width || length < (DWORD)pitch * Height * 3 / 2)
			return E_UNEXPECTED;

		auto view = View();
		if (view)
		{
			auto header = (Header*)view;
			auto now = (LONG64)GetTickCount64();
			InterlockedExchange64(&header->readerTick, now);
			if (now - header->writerTick < 2000)
			{
				for (int attempt = 0; attempt < 3; attempt++)
				{
					auto before = InterlockedCompareExchange64(&header->sequence, 0, 0);
					if (before & 1)
					{
						Sleep(1);
						continue;
					}
					CopyPlanes(view + HeaderBytes, dst, pitch);
					if (InterlockedCompareExchange64(&header->sequence, 0, 0) == before)
						return S_OK;
				}
				return S_OK; // a frame written while copying: still better than black
			}
		}
		Black(dst, pitch);
		return S_OK;
	}
}

HRESULT MediaStream::Initialize(IMFMediaSource* source, int index)
{
	RETURN_HR_IF_NULL(E_POINTER, source);
	_source = source;
	_index = index;

	RETURN_IF_FAILED(SetGUID(MF_DEVICESTREAM_STREAM_CATEGORY, PINNAME_VIDEO_CAPTURE));
	RETURN_IF_FAILED(SetUINT32(MF_DEVICESTREAM_STREAM_ID, index));
	RETURN_IF_FAILED(SetUINT32(MF_DEVICESTREAM_FRAMESERVER_SHARED, 1));
	RETURN_IF_FAILED(SetUINT32(MF_DEVICESTREAM_ATTRIBUTE_FRAMESOURCE_TYPES, MFFrameSourceTypes::MFFrameSourceTypes_Color));

	RETURN_IF_FAILED(MFCreateEventQueue(&_queue));

	// PhoneBox: NV12 only, the size the agent writes
	auto types = wil::make_unique_cotaskmem_array<wil::com_ptr_nothrow<IMFMediaType>>(1);

#define NUM_IMAGE_COLS 1920
#define NUM_IMAGE_ROWS 1080

	wil::com_ptr_nothrow<IMFMediaType> nv12Type;
	RETURN_IF_FAILED(MFCreateMediaType(&nv12Type));
	nv12Type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
	nv12Type->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12);
	nv12Type->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
	nv12Type->SetUINT32(MF_MT_ALL_SAMPLES_INDEPENDENT, TRUE);
	MFSetAttributeSize(nv12Type.get(), MF_MT_FRAME_SIZE, NUM_IMAGE_COLS, NUM_IMAGE_ROWS);
	nv12Type->SetUINT32(MF_MT_DEFAULT_STRIDE, NUM_IMAGE_COLS);
	MFSetAttributeRatio(nv12Type.get(), MF_MT_FRAME_RATE, 30, 1);
	// frame size * pixel bit size * framerate
	auto bitrate = (uint32_t)(NUM_IMAGE_COLS * 1.5 * NUM_IMAGE_ROWS * 8 * 30);
	nv12Type->SetUINT32(MF_MT_AVG_BITRATE, bitrate);
	MFSetAttributeRatio(nv12Type.get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
	types[0] = nv12Type.detach();

	RETURN_IF_FAILED_MSG(MFCreateStreamDescriptor(_index, (DWORD)types.size(), types.get(), &_descriptor), "MFCreateStreamDescriptor failed");

	wil::com_ptr_nothrow<IMFMediaTypeHandler> handler;
	RETURN_IF_FAILED(_descriptor->GetMediaTypeHandler(&handler));
	TraceMFAttributes(handler.get(), L"MediaTypeHandler");
	RETURN_IF_FAILED(handler->SetCurrentMediaType(types[0]));

	return S_OK;
}

HRESULT MediaStream::Start(IMFMediaType* type)
{
	RETURN_HR_IF(MF_E_SHUTDOWN, !_queue || !_allocator);

	if (type)
	{
		RETURN_IF_FAILED(type->GetGUID(MF_MT_SUBTYPE, &_format));
		WINTRACE(L"MediaStream::Start format: %s", GUID_ToStringW(_format).c_str());
	}

	RETURN_IF_FAILED(_allocator->InitializeSampleAllocator(10, type));
	RETURN_IF_FAILED(_queue->QueueEventParamVar(MEStreamStarted, GUID_NULL, S_OK, nullptr));
	_state = MF_STREAM_STATE_RUNNING;
	return S_OK;
}

HRESULT MediaStream::Stop()
{
	RETURN_HR_IF(MF_E_SHUTDOWN, !_queue || !_allocator);

	RETURN_IF_FAILED(_allocator->UninitializeSampleAllocator());
	RETURN_IF_FAILED(_queue->QueueEventParamVar(MEStreamStopped, GUID_NULL, S_OK, nullptr));
	_state = MF_STREAM_STATE_STOPPED;
	return S_OK;
}

MFSampleAllocatorUsage MediaStream::GetAllocatorUsage()
{
	return MFSampleAllocatorUsage_UsesProvidedAllocator;
}

HRESULT MediaStream::SetAllocator(IUnknown* allocator)
{
	RETURN_HR_IF_NULL(E_POINTER, allocator);
	_allocator.reset();
	RETURN_HR(allocator->QueryInterface(&_allocator));
}

HRESULT MediaStream::SetD3DManager(IUnknown* manager)
{
	RETURN_HR_IF_NULL(E_POINTER, manager);

	// PhoneBox: frames come from memory, so samples stay in memory too (no GPU surfaces)
	return S_OK;
}

void MediaStream::Shutdown()
{
	if (_queue)
	{
		LOG_IF_FAILED_MSG(_queue->Shutdown(), "Queue shutdown failed");
		_queue.reset();
	}

	_descriptor.reset();
	_source.reset();
	_attributes.reset();
}

// IMFMediaEventGenerator
STDMETHODIMP MediaStream::BeginGetEvent(IMFAsyncCallback* pCallback, IUnknown* punkState)
{
	//WINTRACE(L"MediaSource::BeginGetEvent");
	winrt::slim_lock_guard lock(_lock);
	RETURN_HR_IF(MF_E_SHUTDOWN, !_queue);

	RETURN_IF_FAILED(_queue->BeginGetEvent(pCallback, punkState));
	return S_OK;
}

STDMETHODIMP MediaStream::EndGetEvent(IMFAsyncResult* pResult, IMFMediaEvent** ppEvent)
{
	//WINTRACE(L"MediaStream::EndGetEvent");
	RETURN_HR_IF_NULL(E_POINTER, ppEvent);
	*ppEvent = nullptr;
	winrt::slim_lock_guard lock(_lock);
	RETURN_HR_IF(MF_E_SHUTDOWN, !_queue);

	RETURN_IF_FAILED(_queue->EndGetEvent(pResult, ppEvent));
	return S_OK;
}

STDMETHODIMP MediaStream::GetEvent(DWORD dwFlags, IMFMediaEvent** ppEvent)
{
	WINTRACE(L"MediaStream::GetEvent");
	RETURN_HR_IF_NULL(E_POINTER, ppEvent);
	*ppEvent = nullptr;
	winrt::slim_lock_guard lock(_lock);
	RETURN_HR_IF(MF_E_SHUTDOWN, !_queue);

	RETURN_IF_FAILED(_queue->GetEvent(dwFlags, ppEvent));
	return S_OK;
}

STDMETHODIMP MediaStream::QueueEvent(MediaEventType met, REFGUID guidExtendedType, HRESULT hrStatus, const PROPVARIANT* pvValue)
{
	WINTRACE(L"MediaStream::QueueEvent");
	winrt::slim_lock_guard lock(_lock);
	RETURN_HR_IF(MF_E_SHUTDOWN, !_queue);

	RETURN_IF_FAILED(_queue->QueueEventParamVar(met, guidExtendedType, hrStatus, pvValue));
	return S_OK;
}

// IMFMediaStream
STDMETHODIMP MediaStream::GetMediaSource(IMFMediaSource** ppMediaSource)
{
	WINTRACE(L"MediaSource::GetMediaSource");
	RETURN_HR_IF_NULL(E_POINTER, ppMediaSource);
	*ppMediaSource = nullptr;
	RETURN_HR_IF(MF_E_SHUTDOWN, !_source);

	RETURN_IF_FAILED(_source.copy_to(ppMediaSource));
	return S_OK;
}

STDMETHODIMP MediaStream::GetStreamDescriptor(IMFStreamDescriptor** ppStreamDescriptor)
{
	WINTRACE(L"MediaStream::GetStreamDescriptor");
	RETURN_HR_IF_NULL(E_POINTER, ppStreamDescriptor);
	*ppStreamDescriptor = nullptr;
	winrt::slim_lock_guard lock(_lock);
	RETURN_HR_IF(MF_E_SHUTDOWN, !_descriptor);

	RETURN_IF_FAILED(_descriptor.copy_to(ppStreamDescriptor));
	return S_OK;
}

STDMETHODIMP MediaStream::RequestSample(IUnknown* pToken)
{
	//WINTRACE(L"MediaStream::RequestSample pToken:%p", pToken);
	winrt::slim_lock_guard lock(_lock);
	RETURN_HR_IF(MF_E_SHUTDOWN, !_allocator || !_queue);

	wil::com_ptr_nothrow<IMFSample> sample;
	RETURN_IF_FAILED(_allocator->AllocateSample(&sample));
	RETURN_IF_FAILED(sample->SetSampleTime(MFGetSystemTime()));
	RETURN_IF_FAILED(sample->SetSampleDuration(333333));

	// PhoneBox: the agent's latest frame
	wil::com_ptr_nothrow<IMFMediaBuffer> mediaBuffer;
	RETURN_IF_FAILED(sample->GetBufferByIndex(0, &mediaBuffer));
	wil::com_ptr_nothrow<IMF2DBuffer2> buffer2D;
	RETURN_IF_FAILED(mediaBuffer->QueryInterface(IID_PPV_ARGS(&buffer2D)));
	BYTE* scanline;
	LONG pitch;
	BYTE* start;
	DWORD length;
	RETURN_IF_FAILED(buffer2D->Lock2DSize(MF2DBuffer_LockFlags_Write, &scanline, &pitch, &start, &length));
	auto filled = PhoneBoxFrames::Fill(scanline, pitch, length);
	buffer2D->Unlock2D();
	RETURN_IF_FAILED(filled);

	if (pToken)
	{
		RETURN_IF_FAILED(sample->SetUnknown(MFSampleExtension_Token, pToken));
	}
	RETURN_IF_FAILED(_queue->QueueEventParamUnk(MEMediaSample, GUID_NULL, S_OK, sample.get()));
	return S_OK;
}

// IMFMediaStream2
STDMETHODIMP MediaStream::SetStreamState(MF_STREAM_STATE value)
{
	WINTRACE(L"MediaStream::SetStreamState current:%u value:%u", _state, value);
	if (_state = value)
		return S_OK;
	switch (value)
	{
	case MF_STREAM_STATE_PAUSED:
		if (_state != MF_STREAM_STATE_RUNNING)
			RETURN_HR(MF_E_INVALID_STATE_TRANSITION);

		_state = value;
		break;

	case MF_STREAM_STATE_RUNNING:
		RETURN_IF_FAILED(Start(nullptr));
		break;

	case MF_STREAM_STATE_STOPPED:
		RETURN_IF_FAILED(Stop());
		break;

	default:
		RETURN_HR(MF_E_INVALID_STATE_TRANSITION);
		break;
	}
	return S_OK;
}

STDMETHODIMP MediaStream::GetStreamState(MF_STREAM_STATE* value)
{
	WINTRACE(L"MediaStream::GetStreamState state:%u", _state);
	RETURN_HR_IF_NULL(E_POINTER, value);
	*value = _state;
	return S_OK;
}

// IKsControl
STDMETHODIMP_(NTSTATUS) MediaStream::KsProperty(PKSPROPERTY property, ULONG length, LPVOID data, ULONG dataLength, ULONG* bytesReturned)
{
	WINTRACE(L"MediaStream::KsProperty len:%u data:%p dataLength:%u", length, data, dataLength);
	RETURN_HR_IF_NULL(E_POINTER, property);
	RETURN_HR_IF_NULL(E_POINTER, bytesReturned);
	winrt::slim_lock_guard lock(_lock);

	WINTRACE(L"MediaStream::KsProperty prop:%s", PKSIDENTIFIER_ToString(property, length).c_str());

	return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
}

STDMETHODIMP_(NTSTATUS) MediaStream::KsMethod(PKSMETHOD method, ULONG length, LPVOID data, ULONG dataLength, ULONG* bytesReturned)
{
	WINTRACE(L"MediaStream::KsMethod len:%u data:%p dataLength:%u", length, data, dataLength);
	RETURN_HR_IF_NULL(E_POINTER, method);
	RETURN_HR_IF_NULL(E_POINTER, bytesReturned);
	winrt::slim_lock_guard lock(_lock);

	WINTRACE(L"MediaStream::KsMethod method:%s", PKSIDENTIFIER_ToString(method, length).c_str());

	return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
}

STDMETHODIMP_(NTSTATUS) MediaStream::KsEvent(PKSEVENT evt, ULONG length, LPVOID data, ULONG dataLength, ULONG* bytesReturned)
{
	WINTRACE(L"MediaStream::KsEvent evt:%p len:%u data:%p dataLength:%u", evt, length, data, dataLength);
	RETURN_HR_IF_NULL(E_POINTER, bytesReturned);
	winrt::slim_lock_guard lock(_lock);

	WINTRACE(L"MediaStream::KsEvent event:%s", PKSIDENTIFIER_ToString(evt, length).c_str());
	return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
}
