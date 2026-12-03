const imageTypes = new Set(["image/png", "image/jpeg", "image/webp"]);

export function isSupportedImage(file) {
  return imageTypes.has(file.type) && file.size > 0 && file.size <= 4 * 1024 * 1024;
}

export function readImage(file) {
  return new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => resolve(reader.result);
    reader.onerror = () => reject(new Error("Không đọc được ảnh."));
    reader.readAsDataURL(file);
  });
}
