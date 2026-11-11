// The app loads the game's own iggy_w64.dll from the game folder before this DLL, so the import binds to that copy.

#include <windows.h>
#include "rrCore.h"
// rrCore.h only knows MSVC inline asm for its break macro
#undef RR_BREAK
#define RR_BREAK() __debugbreak()
#include "gdraw_d3d11.cpp"

#include <stdio.h>
#include <stdlib.h>
#include <vector>
#include <string>

#define HOST_API extern "C" __declspec(dllexport)

typedef void(__cdecl *LogCallback)(int kind, const char *text);

enum LogKind
{
   LOG_INFO = 0,
   LOG_WARNING = 1,
   LOG_TRACE = 2,
   LOG_CALLBACK = 3,
   LOG_ERROR = 4,
};

static LogCallback logCallback;
static ID3D11Device *device;
static ID3D11DeviceContext *context;
static ID3D11Texture2D *colorTexture;
static ID3D11RenderTargetView *colorView;
static ID3D11Texture2D *depthTexture;
static ID3D11DepthStencilView *depthView;
static ID3D11Texture2D *readbackTexture;
static int targetWidth, targetHeight;
static bool iggyStarted;

static Iggy *player;
static std::vector<IggyLibrary> libraries;
static std::vector<std::pair<GDrawTexture *, ID3D11ShaderResourceView *>> textures;
// Set when the picture can change without a tick (open, AS3 call, key), so Preview_Frame draws even with no tick
static bool needsDraw;
// Iggy may keep pointers into the movie bytes, so each buffer lives until the movie closes.
static std::vector<void *> movieBuffers;

static void Log(int kind, const char *format, ...)
{
   if (!logCallback)
      return;

   char text[2048];
   va_list args;
   va_start(args, format);
   vsnprintf(text, sizeof(text), format, args);
   va_end(args);
   logCallback(kind, text);
}

static std::string ToUtf8(const IggyUTF16 *text, int length)
{
   if (!text || length <= 0)
      return std::string();

   int size = WideCharToMultiByte(CP_UTF8, 0, (const wchar_t *)text, length, NULL, 0, NULL, NULL);
   std::string result(size, '\0');
   WideCharToMultiByte(CP_UTF8, 0, (const wchar_t *)text, length, &result[0], size, NULL, NULL);
   return result;
}

static std::string ValueText(const IggyDataValue &value)
{
   char text[64];

   switch (value.type)
   {
   case IGGY_DATATYPE_undefined: return "undefined";
   case IGGY_DATATYPE_null: return "null";
   case IGGY_DATATYPE_boolean: return value.boolval ? "true" : "false";
   case IGGY_DATATYPE_number:
      snprintf(text, sizeof(text), "%g", value.number);
      return text;
   case IGGY_DATATYPE_string_UTF8: return "\"" + std::string(value.string8.string, value.string8.length) + "\"";
   case IGGY_DATATYPE_string_UTF16: return "\"" + ToUtf8(value.string16.string, value.string16.length) + "\"";
   case IGGY_DATATYPE_array: return "[array]";
   case IGGY_DATATYPE_object: return "[object]";
   case IGGY_DATATYPE_displayobj: return "[display object]";
   default:
      snprintf(text, sizeof(text), "[type %d]", value.type);
      return text;
   }
}

static void *RADLINK IggyAlloc(void *, size_t size, size_t *returned)
{
   *returned = size;
   return _aligned_malloc(size, 16);
}

static void RADLINK IggyFree(void *, void *pointer)
{
   _aligned_free(pointer);
}

static void RADLINK OnWarning(void *, Iggy *, IggyResult code, const char *message)
{
   Log(LOG_WARNING, "[%d] %s", (int)code, message ? message : "");
}

static void RADLINK OnTrace(void *, Iggy *, const char *text, S32 length)
{
   std::string line(text ? text : "", text ? length : 0);

   while (!line.empty() && (line.back() == '\n' || line.back() == '\r'))
      line.pop_back();

   // AS3 trace() arrives as the text, then a separate newline
   if (line.empty())
      return;

   Log(LOG_TRACE, "%s", line.c_str());
}

// The game answers these calls with its own menu logic. The preview logs them and returns undefined.
static rrbool RADLINK OnExternalCall(void *, Iggy *, IggyExternalFunctionCallUTF16 *call)
{
   std::string text = ToUtf8(call->function_name.string, call->function_name.length) + "(";

   for (int i = 0; i < call->num_arguments; i++)
   {
      if (i > 0)
         text += ", ";

      text += ValueText(call->arguments[i]);
   }

   Log(LOG_CALLBACK, "%s)", text.c_str());
   return 1;
}

static void __cdecl OnGDrawError(HRESULT hr)
{
   Log(LOG_ERROR, "GDraw D3D error 0x%08X", (unsigned)hr);
}

static bool CreateTargets(int width, int height)
{
   D3D11_TEXTURE2D_DESC desc = {};
   desc.Width = width;
   desc.Height = height;
   desc.MipLevels = 1;
   desc.ArraySize = 1;
   desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
   desc.SampleDesc.Count = 1;
   desc.Usage = D3D11_USAGE_DEFAULT;
   desc.BindFlags = D3D11_BIND_RENDER_TARGET;

   if (FAILED(device->CreateTexture2D(&desc, NULL, &colorTexture)) || FAILED(device->CreateRenderTargetView(colorTexture, NULL, &colorView)))
      return false;

   desc.Format = DXGI_FORMAT_D24_UNORM_S8_UINT;
   desc.BindFlags = D3D11_BIND_DEPTH_STENCIL;

   if (FAILED(device->CreateTexture2D(&desc, NULL, &depthTexture)) || FAILED(device->CreateDepthStencilView(depthTexture, NULL, &depthView)))
      return false;

   desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
   desc.BindFlags = 0;
   desc.Usage = D3D11_USAGE_STAGING;
   desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;

   if (FAILED(device->CreateTexture2D(&desc, NULL, &readbackTexture)))
      return false;

   targetWidth = width;
   targetHeight = height;
   return true;
}

HOST_API int Preview_Start(int width, int height, LogCallback log)
{
   logCallback = log;

   if (iggyStarted)
      return 1;

   UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT;
   D3D_FEATURE_LEVEL levels[] = { D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_10_1, D3D_FEATURE_LEVEL_10_0 };
   HRESULT hr = D3D11CreateDevice(NULL, D3D_DRIVER_TYPE_HARDWARE, NULL, flags, levels, 3, D3D11_SDK_VERSION, &device, NULL, &context);

   if (FAILED(hr))
   {
      Log(LOG_ERROR, "D3D11CreateDevice failed: 0x%08X", (unsigned)hr);
      return 0;
   }

   if (!CreateTargets(width, height))
   {
      Log(LOG_ERROR, "Could not create the %dx%d render target", width, height);
      return 0;
   }

   // Same setup as the game: IggyInit, then bool properties 1, 3 and 4 on and 2 off.
   // IggyInit comes first because GDraw allocates through IggyGDrawMalloc.
   IggyAllocator allocator = {};
   allocator.mem_alloc = IggyAlloc;
   allocator.mem_free = IggyFree;
   IggyInit(&allocator);
   IggyConfigureBool(IGGY_CONFIGURE_BOOL_IgnoreFlashVersion, 1);
   IggyConfigureBool(IGGY_CONFIGURE_BOOL_SuppressAntialiasingOnAllBitmaps, 1);
   IggyConfigureBool(IGGY_CONFIGURE_BOOL_SuppressAntialiasingOn9SliceBitmaps, 1);
   IggyConfigureBool(IGGY_CONFIGURE_BOOL_NeverDelayGotoProcessing, 0);

   // The GDraw defaults are sized for one small movie. Menus with many textures and 1080p filters need more.
   gdraw_D3D11_SetResourceLimits(GDRAW_D3D11_RESOURCE_rendertarget, MAX_RENDER_STACK_DEPTH + 1, 256 * 1024 * 1024);
   gdraw_D3D11_SetResourceLimits(GDRAW_D3D11_RESOURCE_texture, 4000, 256 * 1024 * 1024);
   gdraw_D3D11_SetResourceLimits(GDRAW_D3D11_RESOURCE_vertexbuffer, 8000, 64 * 1024 * 1024);
   gdraw_D3D11_SetResourceLimits(GDRAW_D3D11_RESOURCE_dynbuffer, 0, 4 * 1024 * 1024);

   GDrawFunctions *gdrawFunctions = gdraw_D3D11_CreateContext(device, context, width, height);

   if (!gdrawFunctions)
   {
      Log(LOG_ERROR, "gdraw_D3D11_CreateContext failed");
      return 0;
   }

   gdraw_D3D11_SetErrorHandler(OnGDrawError);
   IggySetGDraw(gdrawFunctions);
   // As in the game: characters missing from a movie's embedded font come from sysfont01
   IggyFontSetFallbackFontUTF8("sysfont01", -1, IGGY_FONTFLAG_none);
   IggySetWarningCallback(OnWarning, NULL);
   IggySetTraceCallbackUTF8(OnTrace, NULL);
   IggySetAS3ExternalFunctionCallbackUTF16(OnExternalCall, NULL);

   iggyStarted = true;
   Log(LOG_INFO, "Iggy %s started, %dx%d target", IggyVersion, width, height);
   return 1;
}

static U16 ReadU16(const U8 *data, int offset) { return *(const U16 *)(data + offset); }
static U32 ReadU32(const U8 *data, int offset) { return *(const U32 *)(data + offset); }

static bool IsOggytex(const U8 *data, int size)
{
   return data && size >= 0x10 && memcmp(data, "oggytex", 8) == 0;
}

// Bytes per 4x4 block for block-compressed formats, 0 for the 32-bit formats (4 bytes per pixel)
static U32 GetBlockBytes(DXGI_FORMAT format)
{
   switch (format)
   {
   case DXGI_FORMAT_BC1_UNORM:
   case DXGI_FORMAT_BC1_UNORM_SRGB:
   case DXGI_FORMAT_BC4_UNORM:
   case DXGI_FORMAT_BC4_SNORM:
      return 8;
   case DXGI_FORMAT_BC2_UNORM:
   case DXGI_FORMAT_BC2_UNORM_SRGB:
   case DXGI_FORMAT_BC3_UNORM:
   case DXGI_FORMAT_BC3_UNORM_SRGB:
   case DXGI_FORMAT_BC5_UNORM:
   case DXGI_FORMAT_BC5_SNORM:
   case DXGI_FORMAT_BC6H_UF16:
   case DXGI_FORMAT_BC6H_SF16:
   case DXGI_FORMAT_BC7_UNORM:
   case DXGI_FORMAT_BC7_UNORM_SRGB:
      return 16;
   default:
      return 0;
   }
}

static ID3D11ShaderResourceView *CreateTextureFromDds(const U8 *dds, U32 size)
{
   if (size < 128 || memcmp(dds, "DDS ", 4) != 0)
      return NULL;

   U32 height = ReadU32(dds, 12);
   U32 width = ReadU32(dds, 16);
   U32 mipCount = ReadU32(dds, 28);
   U32 formatFlags = ReadU32(dds, 80);
   U32 fourCC = ReadU32(dds, 84);
   U32 bitCount = ReadU32(dds, 88);
   U32 redMask = ReadU32(dds, 92);
   DXGI_FORMAT format = DXGI_FORMAT_UNKNOWN;
   U32 offset = 128;

   if (mipCount == 0)
      mipCount = 1;

   switch (fourCC)
   {
   case MAKEFOURCC('D', 'X', 'T', '1'):
      format = DXGI_FORMAT_BC1_UNORM;
      break;
   case MAKEFOURCC('D', 'X', 'T', '3'):
      format = DXGI_FORMAT_BC2_UNORM;
      break;
   case MAKEFOURCC('D', 'X', 'T', '5'):
      format = DXGI_FORMAT_BC3_UNORM;
      break;
   case MAKEFOURCC('D', 'X', '1', '0'):
      // Extended header: the DXGI format follows the normal header (the loose font and title mods use BC7)
      if (size < 148)
         break;

      format = (DXGI_FORMAT)ReadU32(dds, 128);
      offset = 148;
      break;
   case 0:
      switch (bitCount)
      {
      case 32:
         if (formatFlags & 0x40)
            format = redMask == 0x000000FF ? DXGI_FORMAT_R8G8B8A8_UNORM : DXGI_FORMAT_B8G8R8A8_UNORM;
         break;
      case 8:
         // 8-bit luminance (sysfont): D3D11 has no luminance format, so it becomes RGBA below
         if (formatFlags & 0x20000)
            format = DXGI_FORMAT_R8G8B8A8_UNORM;
         break;
      }
      break;
   }

   if (format == DXGI_FORMAT_UNKNOWN)
   {
      Log(LOG_WARNING, "Unsupported DDS format (fourCC 0x%08X, %u bits)", fourCC, bitCount);
      return NULL;
   }

   U32 blockBytes = GetBlockBytes(format);

   std::vector<U8> expanded;

   if (fourCC == 0 && bitCount == 8)
   {
      expanded.reserve((size - offset) * 4);

      for (U32 i = offset; i < size; i++)
         expanded.insert(expanded.end(), { dds[i], dds[i], dds[i], 255 });

      dds = expanded.data();
      size = (U32)expanded.size();
      offset = 0;
   }

   std::vector<D3D11_SUBRESOURCE_DATA> levels(mipCount);
   U32 levelWidth = width, levelHeight = height;

   for (U32 level = 0; level < mipCount; level++)
   {
      U32 pitch = blockBytes ? ((levelWidth + 3) / 4) * blockBytes : levelWidth * 4;
      U32 rows = blockBytes ? (levelHeight + 3) / 4 : levelHeight;

      if (offset + pitch * rows > size)
      {
         mipCount = level;
         break;
      }

      levels[level].pSysMem = dds + offset;
      levels[level].SysMemPitch = pitch;
      offset += pitch * rows;
      levelWidth = levelWidth > 1 ? levelWidth / 2 : 1;
      levelHeight = levelHeight > 1 ? levelHeight / 2 : 1;
   }

   if (mipCount == 0)
   {
      Log(LOG_WARNING, "DDS blob is smaller than its %ux%u header says", width, height);
      return NULL;
   }

   D3D11_TEXTURE2D_DESC desc = {};
   desc.Width = width;
   desc.Height = height;
   desc.MipLevels = mipCount;
   desc.ArraySize = 1;
   desc.Format = format;
   desc.SampleDesc.Count = 1;
   desc.Usage = D3D11_USAGE_IMMUTABLE;
   desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;

   ID3D11Texture2D *texture = NULL;
   ID3D11ShaderResourceView *view = NULL;

   if (FAILED(device->CreateTexture2D(&desc, levels.data(), &texture)))
      return NULL;

   device->CreateShaderResourceView(texture, NULL, &view);
   texture->Release();
   return view;
}

static bool InstallTexture(IggyGeneric *generic, U16 id, const U8 *blob, U32 size)
{
   ID3D11ShaderResourceView *view = CreateTextureFromDds(blob, size);

   if (!view)
   {
      Log(LOG_WARNING, "Texture %u was not installed: bad DDS blob", id);
      return false;
   }

   GDrawTexture *handle = gdraw_D3D11_WrappedTextureCreate(view);
   textures.push_back({ handle, view });
   IggyGenericSetTextureFromResource(generic, id, handle);
   return true;
}

struct OggytexEntry
{
   U16 id;
   U16 source;
   const U8 *blob;
   U32 size;
};

// blob is NULL when the entry has no blob or its blob is outside the file.
static bool ReadEntry(const U8 *file, int fileSize, U32 index, OggytexEntry *entry)
{
   if (!IsOggytex(file, fileSize) || index >= ReadU32(file, 8))
      return false;

   U32 at = ReadU32(file, 12) + index * 16;

   if (at + 16 > (U32)fileSize)
      return false;

   U32 size = ReadU32(file, at + 4), offset = ReadU32(file, at + 8);
   entry->id = ReadU16(file, at);
   entry->source = ReadU16(file, at + 2);
   entry->blob = size && offset + size <= (U32)fileSize ? file + offset : NULL;
   entry->size = size;
   return true;
}

static bool FindEntry(const U8 *file, int fileSize, U16 id, OggytexEntry *entry)
{
   for (U32 i = 0; ReadEntry(file, fileSize, i, entry); i++)
   {
      if (entry->id == id)
         return true;
   }

   return false;
}

// Same pairing as the game's own texture install, for one stream (.iggytex) and two streams (.iggytex and .iggyted).
static int InstallTextures(IggyGeneric *generic, const U8 *tex, int texSize, const U8 *ted, int tedSize)
{
   int installed = 0;
   bool twoStreams = IsOggytex(ted, tedSize);
   const U8 *list = twoStreams ? ted : tex;
   int listSize = twoStreams ? tedSize : texSize;
   OggytexEntry entry, source;

   for (U32 i = 0; ReadEntry(list, listSize, i, &entry); i++)
   {
      if (twoStreams && entry.source != 0xFFFF)
      {
         if (!FindEntry(tex, texSize, entry.source, &source))
            continue;

         entry.blob = source.blob;
         entry.size = source.size;
      }

      if (entry.blob && InstallTexture(generic, entry.id, entry.blob, entry.size))
         installed++;
   }

   return installed;
}

static void *KeepCopy(const void *data, int size)
{
   void *copy = malloc(size);
   memcpy(copy, data, size);
   movieBuffers.push_back(copy);
   return copy;
}

// url must be the import path the movies use, for example ../../../msg/sysfont01.swf.
HOST_API int Preview_AddLibrary(const char *url, const void *iggy, int iggySize, const void *tex, int texSize, const void *ted, int tedSize)
{
   if (!iggyStarted)
      return 0;

   IggyLibrary library = IggyLibraryCreateFromMemory(url, KeepCopy(iggy, iggySize), iggySize, NULL);

   if (library == IGGY_INVALID_LIBRARY)
   {
      Log(LOG_ERROR, "IggyLibraryCreateFromMemory failed for %s", url);
      return 0;
   }

   libraries.push_back(library);
   int installed = InstallTextures(IggyLibraryGetGeneric(library), (const U8 *)tex, texSize, (const U8 *)ted, tedSize);
   Log(LOG_INFO, "Library %s: %d textures", url, installed);
   return 1;
}

HOST_API int Preview_OpenMovie(const void *iggy, int iggySize, const void *tex, int texSize, const void *ted, int tedSize)
{
   if (!iggyStarted || player)
      return 0;

   player = IggyPlayerCreateFromMemory(KeepCopy(iggy, iggySize), iggySize, NULL);

   if (!player)
   {
      Log(LOG_ERROR, "IggyPlayerCreateFromMemory failed");
      return 0;
   }

   IggyPlayerInitializeAndTickRS(player);
   IggyPlayerPlay(player);
   int installed = InstallTextures(IggyPlayerGetGeneric(player), (const U8 *)tex, texSize, (const U8 *)ted, tedSize);
   IggyPlayerSetDisplaySize(player, targetWidth, targetHeight);

   IggyProperties *properties = IggyPlayerProperties(player);
   Log(LOG_INFO, "Movie %dx%d at %.0f fps: %d textures", properties->movie_width_in_pixels, properties->movie_height_in_pixels,
       properties->movie_frame_rate_current_in_fps, installed);
   needsDraw = true;
   return 1;
}

enum CallArgumentType
{
   ARGUMENT_NUMBER = 0,
   ARGUMENT_BOOLEAN = 1,
   ARGUMENT_STRING = 2,
};

// Calls an AS3 function the movie registered with ExternalInterface.addCallback, the way the game drives its menus.
// types[i] picks numbers[i] or strings[i] for argument i.
HOST_API int Preview_Call(const char *name, int count, const int *types, const double *numbers, const wchar_t **strings)
{
   if (!player)
      return 0;

   std::vector<IggyDataValue> args(count > 0 ? count : 0);

   for (int i = 0; i < count; i++)
   {
      switch (types[i])
      {
      case ARGUMENT_STRING:
         args[i].type = IGGY_DATATYPE_string_UTF16;
         args[i].string16.string = (IggyUTF16 *)strings[i];
         args[i].string16.length = (S32)wcslen(strings[i]);
         break;
      case ARGUMENT_BOOLEAN:
         args[i].type = IGGY_DATATYPE_boolean;
         args[i].boolval = numbers[i] != 0;
         break;
      default:
         args[i].type = IGGY_DATATYPE_number;
         args[i].number = numbers[i];
         break;
      }
   }

   IggyDataValue result = {};
   IggyName function = IggyPlayerCreateFastNameUTF8(player, name, (S32)strlen(name));
   IggyResult status = IggyPlayerCallFunctionRS(player, &result, function, count, args.data());

   if (status != IGGY_RESULT_SUCCESS)
   {
      Log(LOG_ERROR, "Call %s failed: Iggy result %d", name, (int)status);
      return 0;
   }

   Log(LOG_INFO, "Called %s, returned %s", name, ValueText(result).c_str());
   needsDraw = true;
   return 1;
}

// Sends one key press or release, the way the game sends pad buttons and keyboard keys.
// code is a Flash key code (the same as the Windows virtual-key code for the keys the game uses).
HOST_API void Preview_Key(int code, int down)
{
   if (!player)
      return;

   IggyEvent event;
   IggyEventResult result;
   IggyMakeEventKey(&event, down ? IGGY_KEYEVENT_Down : IGGY_KEYEVENT_Up, (IggyKeycode)code, IGGY_KEYLOC_Standard);
   IggyPlayerDispatchEventRS(player, &event, &result);
   needsDraw = true;
}

// pixels gets BGRA rows of width * 4 bytes. Returns 0 and leaves pixels alone when nothing ticked and nothing else changed.
HOST_API int Preview_Frame(void *pixels)
{
   if (!player)
      return 0;

   while (IggyPlayerReadyToTick(player))
   {
      IggyPlayerTickRS(player);
      needsDraw = true;
   }

   if (!needsDraw)
      return 0;

   needsDraw = false;

   const float background[4] = { 0.08f, 0.08f, 0.09f, 1.0f };
   context->ClearRenderTargetView(colorView, background);
   context->ClearDepthStencilView(depthView, D3D11_CLEAR_DEPTH | D3D11_CLEAR_STENCIL, 1.0f, 0);
   context->OMSetRenderTargets(1, &colorView, depthView);
   gdraw_D3D11_SetTileOrigin(colorView, depthView, NULL, 0, 0);
   IggyPlayerDraw(player);
   gdraw_D3D11_NoMoreGDrawThisFrame();

   context->CopyResource(readbackTexture, colorTexture);
   D3D11_MAPPED_SUBRESOURCE mapped;

   if (FAILED(context->Map(readbackTexture, 0, D3D11_MAP_READ, 0, &mapped)))
      return 0;

   for (int row = 0; row < targetHeight; row++)
      memcpy((U8 *)pixels + row * targetWidth * 4, (U8 *)mapped.pData + row * mapped.RowPitch, targetWidth * 4);

   context->Unmap(readbackTexture, 0);
   return 1;
}

HOST_API void Preview_CloseMovie()
{
   if (player)
      IggyPlayerDestroy(player);

   for (IggyLibrary library : libraries)
      IggyLibraryDestroy(library);

   for (auto &texture : textures)
   {
      gdraw_D3D11_WrappedTextureDestroy(texture.first);
      texture.second->Release();
   }

   for (void *buffer : movieBuffers)
      free(buffer);

   player = NULL;
   libraries.clear();
   textures.clear();
   movieBuffers.clear();
}
