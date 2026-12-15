using UnityEngine;

// 文字(キネクトの名前など)を、描いているカメラ(シーンビューも含む)の方へ向ける
public class HomeFaceCamera : MonoBehaviour
{
    private void OnWillRenderObject()
    {
        Camera camera = Camera.current;

        if (camera != null)
            transform.rotation = camera.transform.rotation;
    }
}
