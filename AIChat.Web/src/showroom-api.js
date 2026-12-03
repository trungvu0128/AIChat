export async function showroomRequest(path, { body, staffKey, signal } = {}) {
  const headers = {};
  if (body) headers["Content-Type"] = "application/json";
  if (staffKey) headers.Authorization = `Bearer ${staffKey}`;

  let response;
  try {
    response = await fetch(`/api/showroom/${path}`, {
      method: body ? "POST" : "GET", headers, body: body ? JSON.stringify(body) : undefined, signal
    });
  } catch (error) {
    if (signal?.aborted) throw error;
    throw new Error("Không kết nối được với showroom. Hãy thử lại.");
  }

  const data = await response.json().catch(() => null);
  if (!response.ok || data === null) throw new Error(data?.error ?? "Showroom chưa xử lý được yêu cầu. Hãy thử lại.");
  return data;
}
