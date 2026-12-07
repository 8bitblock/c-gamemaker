use crate::{FILETIME_EPOCH, Result};
use sha2::{Digest, Sha256};
use std::{
    ffi::c_void,
    fs::File,
    io::Read,
    path::{Path, PathBuf},
    ptr::{null, null_mut},
};
use windows_sys::Win32::{
    Foundation::*,
    System::{Diagnostics::Debug::*, LibraryLoader::*, Memory::*, Threading::*},
};
pub struct Handle(pub HANDLE);
unsafe impl Send for Handle {}
unsafe impl Sync for Handle {}
impl Drop for Handle {
    fn drop(&mut self) {
        if !self.0.is_null() && self.0 != INVALID_HANDLE_VALUE {
            unsafe {
                CloseHandle(self.0);
            }
        }
    }
}
impl Handle {
    pub fn event() -> Result<Self> {
        let handle = unsafe { CreateEventW(null(), 1, 0, null()) };
        if handle.is_null() {
            Err(std::io::Error::last_os_error().to_string())
        } else {
            Ok(Self(handle))
        }
    }
}
pub fn wide(text: &str) -> Vec<u16> {
    text.encode_utf16().chain(Some(0)).collect()
}
/// Reads a bounded UTF-16 argument through ReadProcessMemory, without dereferencing an untrusted pointer.
pub fn argument_path(pointer: *const c_void) -> Result<PathBuf> {
    let address = pointer as usize;
    let mut units = Vec::new();
    for index in 0..32768 {
        let unit = read::<u16>(
            address
                .checked_add(index * 2)
                .ok_or("Configuration path overflow")?,
        )?;
        if unit == 0 {
            return full_path(
                &String::from_utf16(&units).map_err(|_| "Invalid UTF16 configuration path")?,
            );
        }
        units.push(unit);
    }
    Err("Runtime configuration path is overlong.".into())
}
pub fn full_path(path: &str) -> Result<PathBuf> {
    if path.is_empty() || path.len() > 32767 || !Path::new(path).is_absolute() {
        return Err("Native runtime paths must be absolute.".into());
    }
    let input = wide(path);
    let mut buffer = vec![0u16; 32768];
    let count = unsafe {
        windows_sys::Win32::Storage::FileSystem::GetFullPathNameW(
            input.as_ptr(),
            buffer.len() as u32,
            buffer.as_mut_ptr(),
            null_mut(),
        )
    };
    if count == 0 || count as usize >= buffer.len() {
        return Err("Native runtime path could not be resolved.".into());
    }
    Ok(PathBuf::from(String::from_utf16_lossy(
        &buffer[..count as usize],
    )))
}
pub fn executable() -> Result<PathBuf> {
    let mut buffer = vec![0u16; 32768];
    let size = unsafe { GetModuleFileNameW(null_mut(), buffer.as_mut_ptr(), buffer.len() as u32) };
    if size == 0 || size as usize >= buffer.len() {
        return Err("Cannot read this process's executable path.".into());
    }
    full_path(&String::from_utf16_lossy(&buffer[..size as usize]))
}
pub fn process_ticks() -> Result<i64> {
    let (mut created, mut exited, mut kernel, mut user) = (
        FILETIME::default(),
        FILETIME::default(),
        FILETIME::default(),
        FILETIME::default(),
    );
    if unsafe {
        GetProcessTimes(
            GetCurrentProcess(),
            &mut created,
            &mut exited,
            &mut kernel,
            &mut user,
        )
    } == 0
    {
        return Err("Cannot read the process start time.".into());
    }
    Ok(
        (u64::from(created.dwHighDateTime) << 32 | u64::from(created.dwLowDateTime)) as i64
            + FILETIME_EPOCH,
    )
}
pub fn read_bytes(address: usize, length: usize) -> Result<Vec<u8>> {
    if length > 16 * 1024 * 1024
        || address < 0x10000
        || address
            .checked_add(length)
            .is_none_or(|end| end as u64 > 0x0000_8000_0000_0000u64)
    {
        return Err("Engine memory read exceeded its bounds.".into());
    }
    let mut data = vec![0u8; length];
    let mut actual = 0;
    if unsafe {
        ReadProcessMemory(
            GetCurrentProcess(),
            address as *const c_void,
            data.as_mut_ptr().cast(),
            length,
            &mut actual,
        )
    } == 0
        || actual != length
    {
        return Err(
            "An engine object changed or its metadata is unreadable. Resolve it again.".into(),
        );
    }
    Ok(data)
}
/// # Safety
/// Every bit pattern must be a valid value and the type must contain no references or padding.
pub unsafe trait Pod: Copy {}
macro_rules! pod{($($ty:ty),*)=>{$(unsafe impl Pod for $ty{})*};}
pod!(u8, i8, u16, i16, u32, i32, u64, i64, usize, isize, f32, f64);
unsafe impl<T: Pod, const N: usize> Pod for [T; N] {}
pub fn read<T: Pod>(address: usize) -> Result<T> {
    let bytes = read_bytes(address, std::mem::size_of::<T>())?;
    Ok(unsafe { std::ptr::read_unaligned(bytes.as_ptr().cast::<T>()) })
}
pub fn pointer(address: usize, optional: bool) -> Result<usize> {
    let value = read::<usize>(address)?;
    if optional && value == 0 {
        return Ok(0);
    }
    if value < 0x10000
        || value as u64 >= 0x0000_8000_0000_0000u64
        || value & (std::mem::size_of::<usize>() - 1) != 0
    {
        return Err("The engine object is unavailable or its handle is invalid.".into());
    }
    Ok(value)
}
pub fn expect(address: usize, value: usize) -> Result<()> {
    if read::<usize>(address)? != value {
        Err("An engine object or function differs from the qualified layout.".into())
    } else {
        Ok(())
    }
}
pub fn c_string(address: usize, maximum: usize, controls: bool) -> Result<String> {
    if address == 0 {
        return Ok(String::new());
    }
    let mut bytes = Vec::new();
    while bytes.len() <= maximum {
        let at = address
            .checked_add(bytes.len())
            .ok_or("String address overflow")?;
        let count = 64usize
            .min(4096 - (at & 4095))
            .min(maximum + 1 - bytes.len());
        let chunk = read_bytes(at, count)?;
        for byte in chunk {
            if byte == 0 {
                return String::from_utf8(bytes)
                    .map_err(|_| "Engine string is not valid UTF8.".into());
            }
            if controls && byte < 0x20 {
                return Err("Engine metadata name contains a control character.".into());
            }
            bytes.push(byte);
        }
    }
    Err("Engine string exceeds its bounded length.".into())
}
pub fn module_image() -> Result<(usize, usize)> {
    let base = unsafe { GetModuleHandleW(null()) } as usize;
    if read::<u16>(base)? != 0x5a4d {
        return Err("Invalid executable DOS header.".into());
    }
    let pe = read::<u32>(base + 0x3c)? as usize;
    if !(64..=1024 * 1024).contains(&pe)
        || read::<u32>(base + pe)? != 0x4550
        || read::<u16>(base + pe + 4)? != 0x8664
        || read::<u16>(base + pe + 24)? != 0x20b
    {
        return Err("The target runtime requires a qualified native x64 image.".into());
    }
    Ok((base, read::<u32>(base + pe + 24 + 56)? as usize))
}
pub fn require_code(base: usize, size: usize, address: usize) -> Result<()> {
    let mut info = MEMORY_BASIC_INFORMATION::default();
    if address < base
        || address - base >= size
        || unsafe {
            VirtualQuery(
                address as *const c_void,
                &mut info,
                std::mem::size_of_val(&info),
            )
        } != std::mem::size_of_val(&info)
        || info.State != MEM_COMMIT
        || info.Type != MEM_IMAGE
        || info.AllocationBase as usize != base
        || info.Protect & (PAGE_GUARD | PAGE_NOACCESS) != 0
        || info.Protect
            & (PAGE_EXECUTE | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY)
            == 0
    {
        return Err("An engine function is outside the qualified executable image.".into());
    }
    Ok(())
}
pub fn anchor(base: usize, rva: usize, hex: &str) -> Result<()> {
    if !hex.len().is_multiple_of(2) {
        return Err("Invalid qualification anchor.".into());
    }
    let expected = hex
        .as_bytes()
        .chunks_exact(2)
        .map(|pair| {
            u8::from_str_radix(std::str::from_utf8(pair).map_err(|e| e.to_string())?, 16)
                .map_err(|e| e.to_string())
        })
        .collect::<Result<Vec<_>>>()?;
    if read_bytes(
        base.checked_add(rva).ok_or("Anchor address overflow")?,
        expected.len(),
    )? != expected
    {
        return Err("The loaded engine instructions differ from this runtime's qualified build. No operation was attempted.".into());
    }
    Ok(())
}
pub fn install_slot(slot: usize, expected: usize, replacement: usize) -> Result<()> {
    expect(slot, expected)?;
    let mut protection = 0;
    if unsafe {
        VirtualProtect(
            slot as *const c_void,
            std::mem::size_of::<usize>(),
            PAGE_READWRITE,
            &mut protection,
        )
    } == 0
    {
        return Err("The engine update slot could not be prepared.".into());
    }
    let atom = unsafe { &*(slot as *const std::sync::atomic::AtomicUsize) };
    let changed = atom
        .compare_exchange(
            expected,
            replacement,
            std::sync::atomic::Ordering::SeqCst,
            std::sync::atomic::Ordering::SeqCst,
        )
        .is_ok();
    let mut ignored = 0;
    if unsafe {
        VirtualProtect(
            slot as *const c_void,
            std::mem::size_of::<usize>(),
            protection,
            &mut ignored,
        )
    } == 0
    {
        if changed {
            let _ = atom.compare_exchange(
                replacement,
                expected,
                std::sync::atomic::Ordering::SeqCst,
                std::sync::atomic::Ordering::SeqCst,
            );
        }
        unsafe {
            VirtualProtect(
                slot as *const c_void,
                std::mem::size_of::<usize>(),
                protection,
                &mut ignored,
            );
        }
        return Err("The engine update slot protection could not be restored.".into());
    }
    if !changed {
        return Err("Another component changed the engine update slot.".into());
    }
    Ok(())
}
pub fn hash(path: &Path) -> Result<String> {
    let mut file = File::open(path).map_err(|e| e.to_string())?;
    let length = file.metadata().map_err(|e| e.to_string())?.len();
    if length == 0 || length > 256 * 1024 * 1024 {
        return Err("Native input exceeds the 256 MiB verification bound.".into());
    }
    let mut hasher = Sha256::new();
    let mut count = 0u64;
    let mut buffer = [0u8; 65536];
    loop {
        let n = file.read(&mut buffer).map_err(|e| e.to_string())?;
        if n == 0 {
            break;
        }
        count += n as u64;
        if count > length {
            return Err("The target file changed while it was read.".into());
        }
        hasher.update(&buffer[..n]);
    }
    if count != length {
        return Err("The target file changed while it was read.".into());
    }
    Ok(format!("{:x}", hasher.finalize()))
}
pub fn pin(address: usize) -> Result<usize> {
    let mut module = null_mut();
    if unsafe {
        GetModuleHandleExW(
            GET_MODULE_HANDLE_EX_FLAG_PIN | GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
            address as *const u16,
            &mut module,
        )
    } == 0
    {
        return Err("The target runtime DLL could not be pinned.".into());
    }
    Ok(module as usize)
}
