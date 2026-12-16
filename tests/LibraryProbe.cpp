// Exercise the repaired libraries in the packaged dn2cpp player without loading a scene.
#include <windows.h>
#include <algorithm>
#include <cstdio>
#include <cstring>
#include <vector>
#include <stdexcept>
#include <string>

#include "scripting/il2cpp_api.h"

namespace {
using namespace il2cpp;

void* resolve(const char* name, void* module) {
    return reinterpret_cast<void*>(GetProcAddress(static_cast<HMODULE>(module), name));
}

Il2CppClass* find(const char* ns, const char* name) {
    size_t count = 0;
    const auto** assemblies = il2cpp_domain_get_assemblies(il2cpp_domain_get(), &count);
    for (size_t i = 0; i < count; ++i) {
        auto* image = il2cpp_assembly_get_image(assemblies[i]);
        if (auto* klass = il2cpp_class_from_name(image, ns, name)) return klass;
    }
    throw std::runtime_error(std::string("Missing class ") + ns + "." + name);
}

Il2CppObject* call(Il2CppClass* klass, const char* name, Il2CppObject* target,
                   std::vector<void*> args = {}) {
    auto* method = il2cpp_class_get_method_from_name(klass, name, static_cast<int>(args.size()));
    if (!method) throw std::runtime_error(std::string("Missing method ") + name);
    Il2CppException* error = nullptr;
    auto* result = il2cpp_runtime_invoke(method, target, args.data(), &error);
    if (error) {
        char message[1024] = {};
        il2cpp_format_exception(error, message, sizeof message);
        throw std::runtime_error(std::string(name) + " threw " + message);
    }
    return result;
}

void expect_string(Il2CppObject* value, const char* expected) {
    if (!value || il2cpp_object_get_class(value) != find("System", "String"))
        throw std::runtime_error("Expected a managed string");
    auto* s = reinterpret_cast<Il2CppString*>(value);
    auto* text = il2cpp_string_chars(s);
    size_t n = il2cpp_string_length(s);
    if (n != std::strlen(expected) || !std::equal(text, text + n, expected))
        throw std::runtime_error(std::string("Expected ") + expected);
}

void json_test() {
    auto* klass = find("Newtonsoft.Json", "NetwonsoftJsonConvert");
    const char* json = R"({"key":[3,8],"flag":true,"nested":{"text":"test"}})";
    auto* value = call(klass, "DeserializeObject", nullptr, {il2cpp_string_new(json)});
    expect_string(call(klass, "SerializeObject", nullptr, {value}), json);
    std::puts("PASS embedded JSON round trip");
}

void lua_test() {
    auto* klass = find("LuaInterface", "Lua");
    auto* vm = il2cpp_object_new(klass);
    if (!vm) throw std::runtime_error("Missing Lua instance");
    call(klass, ".ctor", vm);
    auto check = [](Il2CppObject* result) {
        auto* array = reinterpret_cast<Il2CppArray*>(result);
        if (!array || il2cpp_array_length(array) != 1 || !il2cpp_array_data_ptr || !il2cpp_array_data_ptr(array))
            throw std::runtime_error("Expected one Lua result");
        expect_string(*static_cast<Il2CppObject**>(il2cpp_array_data_ptr(array)), "ok");
    };
    const char* round_trip = "local f = function(x) return 41.25+x end; assert(f(0.75)==42); "
                             "assert(loadstring(string.dump(f))(0.75)==42); return 'ok'";
    check(call(klass, "DoString", vm, {il2cpp_string_new(round_trip)}));
    std::puts("PASS Lua source and bytecode");
    const char* imports = "assert(type(luanet.import_type('System.String')) == 'userdata'); "
                          "assert(type(luanet.import_type('System.Math')) == 'userdata'); "
                          "assert(luanet.import_type('System.MissingProbeType') == nil); return 'ok'";
    check(call(klass, "DoString", vm, {il2cpp_string_new(imports)}));
    std::puts("PASS Lua core assembly lookup");
    auto* value_class = find("", "SHGUIview");
    auto* obj = il2cpp_object_new(value_class);
    if (!obj) throw std::runtime_error("Missing test view");
    call(value_class, ".ctor", obj);
    call(klass, "set_Item", vm, {il2cpp_string_new("data"), obj});
    const char* script = "function test() data.x=42; data:SetCursorDraw(true); assert(data.allowCursorDraw); "
                         "data:SetCursorDraw(false); assert(not data.allowCursorDraw and data.x==42); return 'ok' end";
    call(klass, "DoString", vm, {il2cpp_string_new(script)});
    auto* fn = call(klass, "GetFunction", vm, {il2cpp_string_new("test")});
    if (!fn) throw std::runtime_error("Missing test function");
    auto* args = il2cpp_array_new(find("System", "Object"), 0);
    if (!args) throw std::runtime_error("Missing argument array");
    check(call(find("LuaInterface", "LuaFunction"), "Call", fn, {args}));
    auto* field = il2cpp_class_get_field_from_name(value_class, "x");
    if (!field) throw std::runtime_error("Missing view field");
    int32_t x = 0;
    il2cpp_field_get_value(obj, field, &x);
    if (x != 42) throw std::runtime_error("Lua did not update the view");
    call(klass, "Dispose", vm);
    std::puts("PASS managed method invocation and disposal");
}
} // namespace

int wmain(int argc, wchar_t** argv) {
    if (argc != 2) return 2;
    auto module = LoadLibraryW(argv[1]);
    if (!module || !il2cpp::load(resolve, module) || !il2cpp::il2cpp_init("LibraryTest")) {
        std::fprintf(stderr, "Failed to load or initialize the offline assembly\n");
        return 2;
    }
    int failures = 0;
    for (auto test : {json_test, lua_test}) {
        try {
            test();
        } catch (const std::exception& e) {
            std::fprintf(stderr, "FAIL %s\n", e.what());
            ++failures;
        }
    }
    return failures ? 1 : 0;
}
